using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PiWeft.BrowserUser.Tests;

/// <summary>
/// 最小的本地 HTTP 服务：只回一个页面，给集成测试当夹具。
/// 不引 TestServer 之类的依赖，也绕开 HttpListener 在 Linux 上的前缀注册问题。
/// </summary>
internal sealed class LoopbackPage : IDisposable
{
	private readonly TcpListener _listener;
	private readonly CancellationTokenSource _cancellation = new();
	private readonly Task _serve;
	private bool _disposed;

	private readonly string _html;
	private readonly string? _innerHtml;

	/// <param name="html">主页内容。<c>{{inner}}</c> 会替换成跨源 iframe 的地址。</param>
	/// <param name="innerHtml">可选：<c>/inner</c> 返回的内容，用 localhost 访问即跨源。</param>
	public LoopbackPage(string html, string? innerHtml = null)
	{
		_listener = new TcpListener(IPAddress.Loopback, 0);
		_listener.Start();
		var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
		_port = port;
		Url = $"http://127.0.0.1:{port}/";
		_html = html.Replace("{{inner}}", UrlFor("/inner", "localhost"), StringComparison.Ordinal);
		_innerHtml = innerHtml;
		_serve = Task.Run(() => ServeAsync(_cancellation.Token));
	}

	private readonly int _port;

	public string Url { get; }

	/// 同一端口换 host：用来构造跨源 iframe（127.0.0.1 与 localhost 是不同源）。
	public string UrlFor(string path, string host) => $"http://{host}:{_port}{path}";

	private async Task ServeAsync(CancellationToken cancellationToken)
	{
		while (!cancellationToken.IsCancellationRequested)
		{
			TcpClient client;
			try
			{
				client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
			}
			catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException)
			{
				return;
			}

			_ = Task.Run(async () =>
			{
				using (client)
				{
					try
					{
						var stream = client.GetStream();
						var request = await ReadRequestAsync(stream, cancellationToken).ConfigureAwait(false);
						var isInner = _innerHtml is not null && request.StartsWith("GET /inner", StringComparison.Ordinal);
						var body = Encoding.UTF8.GetBytes(isInner ? _innerHtml! : _html);
						var head = Encoding.ASCII.GetBytes(
							"HTTP/1.1 200 OK\r\n" +
							"Content-Type: text/html; charset=utf-8\r\n" +
							"Cache-Control: no-store\r\n" +
							$"Content-Length: {body.Length}\r\n" +
							"Connection: close\r\n\r\n");
						await stream.WriteAsync(head, cancellationToken).ConfigureAwait(false);
						await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
						await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
					}
					catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
					{
						// 连接被对端关掉：这次请求不用回。
					}
				}
			}, cancellationToken);
		}
	}

	/// 读到请求头结束为止：先回再读会让 Chrome 拿到无法解析的半截响应。
	private static async Task<string> ReadRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
	{
		var buffer = new byte[4096];
		var tail = new StringBuilder();
		while (true)
		{
			var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
			if (read <= 0)
			{
				return tail.ToString();
			}

			tail.Append(Encoding.ASCII.GetString(buffer, 0, read));
			var text = tail.ToString();
			if (text.Contains("\r\n\r\n", StringComparison.Ordinal))
			{
				return text;
			}

			if (tail.Length > 64 * 1024)
			{
				return text;
			}
		}
	}

	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;
		_cancellation.Cancel();
		_listener.Stop();
		try
		{
			_serve.Wait(TimeSpan.FromSeconds(5));
		}
		catch (Exception exception) when (exception is AggregateException or OperationCanceledException)
		{
		}

		_cancellation.Dispose();
	}
}
