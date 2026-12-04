using System.Runtime.Versioning;
using PiWeft.Imaging;
using Tmds.DBus.Protocol;

namespace PiWeft.ComputerUse.Linux;

/// <summary>
/// 用 <c>org.freedesktop.portal.Screenshot</c> 截图。Wayland 下没有进程内抓屏接口：
/// 合成器只把画面给 portal，portal 写一个临时 PNG 再把路径递回来。
/// 首次调用会弹一次授权对话框，之后看桌面是否记住这次选择。
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed partial class PortalScreenshot : IDisposable
{
	private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);
	private readonly SemaphoreSlim _gate = new(1, 1);
	private DBusConnection? _connection;
	private int _disposed;

	public async Task<ScreenImage> CaptureAsync(CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
		await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			var connection = await EnsureAsync(cancellationToken).ConfigureAwait(false);
			var uri = await RequestAsync(connection, cancellationToken).ConfigureAwait(false);
			return Load(uri);
		}
		finally
		{
			_gate.Release();
		}
	}

	public void Dispose()
	{
		if (Interlocked.Exchange(ref _disposed, 1) != 0)
		{
			return;
		}

		_connection?.Dispose();
		_connection = null;
		_gate.Dispose();
	}

	private async Task<DBusConnection> EnsureAsync(CancellationToken cancellationToken)
	{
		if (_connection is { } existing)
		{
			return existing;
		}

		var connection = new DBusConnection(DBusAddress.Session!);
		await connection.ConnectAsync().ConfigureAwait(false);
		_connection = connection;
		return connection;
	}

	private static async Task<string> RequestAsync(DBusConnection connection, CancellationToken cancellationToken)
	{
		var token = "piweft" + Guid.NewGuid().ToString("N");
		var owner = (connection.UniqueName ?? string.Empty)
			.TrimStart(':')
			.Replace('.', '_')
			.Replace('-', '_');
		var requestPath = $"/org/freedesktop/portal/desktop/request/{owner}/{token}";
		var completion = new TaskCompletionSource<PortalResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
		using var watch = await connection.WatchSignalAsync(
			sender: null,
			path: requestPath,
			@interface: "org.freedesktop.portal.Request",
			signal: "Response",
			reader: static (Message message, object? _) => ReadResponse(message),
			handler: notification =>
			{
				if (notification.HasValue)
				{
					completion.TrySetResult(notification.Value);
				}
				else if (notification.Exception is { } error)
				{
					completion.TrySetException(error);
				}
			},
			synchronizationContext: null,
			flags: ObserverFlags.None,
			state: null).ConfigureAwait(false);

		MessageBuffer call;
		using (var writer = connection.GetMessageWriter())
		{
			writer.WriteMethodCallHeader(
				"org.freedesktop.portal.Desktop",
				"/org/freedesktop/portal/desktop",
				"org.freedesktop.portal.Screenshot",
				"Screenshot",
				"sa{sv}",
				MessageFlags.None);
			writer.WriteString(string.Empty);
			writer.WriteDictionary(new Dictionary<string, VariantValue>
			{
				["handle_token"] = token,
				// 不要交互框：模型没法点「允许」。被拒时 portal 直接回错误码。
				["interactive"] = false,
				["modal"] = false,
			});
			call = writer.CreateMessage();
		}

		_ = await connection.CallMethodAsync(
			call,
			static (Message message, object? _) => message.GetBodyReader().ReadObjectPathAsString(),
			null).WaitAsync(Timeout, cancellationToken).ConfigureAwait(false);

		var response = await completion.Task.WaitAsync(Timeout, cancellationToken).ConfigureAwait(false);
		if (response.Code != 0)
		{
			throw new ComputerException(response.Code switch
			{
				1 => "桌面拒绝了截图请求：用户取消了授权。",
				2 => "桌面结束截图请求，可能没给屏幕录制权限。",
				_ => $"截图请求失败，portal 返回 {response.Code}。",
			});
		}

		if (!response.Results.TryGetValue("uri", out var uri) || uri.GetString() is not { Length: > 0 } value)
		{
			throw new ComputerException("portal 的回复里没有截图路径。");
		}

		return value;
	}

	private static PortalResponse ReadResponse(Message message)
	{
		var reader = message.GetBodyReader();
		var code = reader.ReadUInt32();
		var results = reader.ReadDictionaryOfStringToVariantValue();
		return new PortalResponse(code, results);
	}

	private static ScreenImage Load(string uri)
	{
		var path = new Uri(uri).LocalPath;
		try
		{
			var bytes = File.ReadAllBytes(path);
			if (!ImageFormats.TryDecodeRgba8(bytes, out var rgba, out var width, out var height, out _))
			{
				throw new ComputerException("portal 给的截图解不开。");
			}

			return new ScreenImage(width, height, rgba);
		}
		finally
		{
			// portal 把文件交出来就归调用方管，留着会在临时目录里堆。
			try
			{
				File.Delete(path);
			}
			catch (IOException)
			{
			}
		}
	}

	private readonly record struct PortalResponse(uint Code, Dictionary<string, VariantValue> Results);
}
