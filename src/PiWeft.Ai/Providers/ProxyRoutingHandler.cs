using System.Net;
using System.Net.Http;

namespace PiWeft.Ai.Providers;

/// <summary>
/// 共享模型客户端的路由层：策略版本变化后换用新的连接池，避免旧代理连接被继续复用。
/// </summary>
internal sealed class ProxyRoutingHandler : HttpMessageHandler
{
	// 旧连接池可能有进行中的流式响应；延迟释放既让在途读取自然结束，也不永久保留旧连接。
	private static readonly TimeSpan RetiredPoolLifetime = TimeSpan.FromMinutes(5);

	private readonly Lock _gate = new();
	private Pool? _current;

	protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
	{
		Pool pool;
		lock (_gate)
		{
			var version = HttpProxyRuntime.Version;
			if (_current is null || _current.Version != version)
			{
				if (_current is { } retired)
				{
					_ = DisposeLaterAsync(retired.Invoker);
				}

				_current = new Pool(version, CreateInvoker());
			}

			pool = _current;
		}

		return pool.Invoker.SendAsync(request, cancellationToken);
	}

	protected override void Dispose(bool disposing)
	{
		if (disposing)
		{
			lock (_gate)
			{
				_current?.Invoker.Dispose();
				_current = null;
			}
		}

		base.Dispose(disposing);
	}

	// 外层 HttpClient 在调用 handler 前已把请求标记为已发送；内层改用 HttpMessageInvoker
	// 直接转发同一请求，避免触发「请求不能重复发送」的检查。
	private static HttpMessageInvoker CreateInvoker() => new(new SocketsHttpHandler
	{
		// 在创建连接池这一刻固定策略；HttpProxyRuntime 变更版本号后会重建连接池。
		Proxy = HttpClient.DefaultProxy,
		PooledConnectionLifetime = TimeSpan.FromMinutes(5),
		AutomaticDecompression = DecompressionMethods.All,
		ConnectTimeout = TimeSpan.FromSeconds(30),
	});

	private static async Task DisposeLaterAsync(HttpMessageInvoker invoker)
	{
		await Task.Delay(RetiredPoolLifetime).ConfigureAwait(false);
		invoker.Dispose();
	}

	private sealed class Pool(int version, HttpMessageInvoker invoker)
	{
		public int Version { get; } = version;

		public HttpMessageInvoker Invoker { get; } = invoker;
	}
}
