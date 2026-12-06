using Tmds.DBus.Protocol;

namespace PiWeft.ComputerUse.Linux;

/// <summary>
/// 往系统剪贴板写入文本。Wayland 下没有「进程内直接发字符」的通道：
/// uinput 只能发键码，任意 Unicode 只能靠「放剪贴板 + Ctrl+V」。
/// 这里用 KDE 的 klipper D-Bus 接口；它不在时明确告诉用户装 wl-clipboard，而不是静默失败。
/// </summary>
internal sealed class ClipboardWriter : IDisposable
{
	private const string Klipper = "org.kde.klipper";
	private const string KlipperPath = "/klipper";
	private const string KlipperInterface = "org.kde.klipper.klipper";
	private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
	private readonly DBusConnection _connection;
	private int _disposed;

	private ClipboardWriter(DBusConnection connection) => _connection = connection;

	/// <summary>没有可用的剪贴板通道时返回 null。</summary>
	public static async Task<ClipboardWriter?> TryCreateAsync(CancellationToken cancellationToken)
	{
		if (DBusAddress.Session is not { Length: > 0 } address)
		{
			return null;
		}

		var connection = new DBusConnection(address);
		var owned = true;
		try
		{
			await connection.ConnectAsync().ConfigureAwait(false);
			if (!await HasKlipperAsync(connection, cancellationToken).ConfigureAwait(false))
			{
				return null;
			}

			var writer = new ClipboardWriter(connection);
			owned = false;
			return writer;
		}
		catch (Exception exception) when (exception is DBusConnectionException or IOException or TimeoutException)
		{
			return null;
		}
		finally
		{
			// 没转交出去的连接要在这里关：没有 klipper 的机器每次建后端都会走到这条路径。
			if (owned)
			{
				connection.Dispose();
			}
		}
	}

	/// <summary>读当前剪贴板文本。剪贴板里是图片或读不到时返回 <see langword="null"/>。</summary>
	public async Task<string?> ReadAsync(CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
		try
		{
			var text = await CallAsync(
				_connection, Klipper, KlipperPath, KlipperInterface, "getClipboardContents", string.Empty,
				static (ref MessageWriter _) => { },
				static (Message message, object? _) => message.GetBodyReader().ReadString(),
				cancellationToken).ConfigureAwait(false);
			return string.IsNullOrEmpty(text) ? null : text;
		}
		catch (Exception exception) when (exception is DBusErrorReplyException or DBusConnectionException or TimeoutException or OperationCanceledException)
		{
			return null;
		}
	}

	/// <summary>写入剪贴板；klipper 拒绝时返回 false。</summary>
	public async Task<bool> WriteAsync(string text, CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
		try
		{
			await CallAsync(
				_connection, Klipper, KlipperPath, KlipperInterface, "setClipboardContents", "s",
				(ref MessageWriter writer) => writer.WriteString(text),
				// setClipboardContents 没有返回值，回复的 body 是空的，别去解字符串。
				static (Message message, object? _) => string.Empty,
				cancellationToken).ConfigureAwait(false);
			return true;
		}
		catch (Exception exception) when (exception is DBusErrorReplyException or DBusConnectionException or TimeoutException or OperationCanceledException)
		{
			return false;
		}
	}

	public void Dispose()
	{
		if (Interlocked.Exchange(ref _disposed, 1) == 0)
		{
			_connection.Dispose();
		}
	}

	private static async Task<bool> HasKlipperAsync(DBusConnection connection, CancellationToken cancellationToken)
	{
		try
		{
			var owner = await CallAsync(
				connection, "org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "GetNameOwner", "s",
				(ref MessageWriter writer) => writer.WriteString(Klipper),
				static (Message message, object? _) => message.GetBodyReader().ReadString(),
				cancellationToken).ConfigureAwait(false);
			return !string.IsNullOrEmpty(owner);
		}
		catch (Exception exception) when (exception is DBusErrorReplyException or DBusConnectionException or TimeoutException or OperationCanceledException)
		{
			return false;
		}
	}

	private static async Task<T> CallAsync<T>(
		DBusConnection connection,
		string destination,
		string path,
		string @interface,
		string member,
		string signature,
		ArgumentWriter writeArguments,
		MessageValueReader<T> reader,
		CancellationToken cancellationToken)
	{
		MessageBuffer call;
		var writer = connection.GetMessageWriter();
		try
		{
			writer.WriteMethodCallHeader(destination, path, @interface, member, signature, MessageFlags.None);
			writeArguments(ref writer);
			call = writer.CreateMessage();
		}
		finally
		{
			writer.Dispose();
		}

		return await connection
			.CallMethodAsync(call, reader, null)
			.WaitAsync(Timeout, cancellationToken)
			.ConfigureAwait(false);
	}

	/// <summary>写方法参数的回调：<c>MessageWriter</c> 是 struct，必须按 ref 传，否则参数写进副本。</summary>
	private delegate void ArgumentWriter(ref MessageWriter writer);
}
