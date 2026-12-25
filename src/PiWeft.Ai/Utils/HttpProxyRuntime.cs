using System.Net;
using System.Net.Http;

namespace PiWeft.Ai;

/// <summary>
/// 进程级代理路由状态：把当前策略装进 <see cref="HttpClient.DefaultProxy"/>，
/// 并给共享客户端一个版本号，策略变化后重建连接池。
/// </summary>
public static class HttpProxyRuntime
{
	private static readonly Lock Gate = new();
	private static HttpProxyPolicy? _current;
	private static IWebProxy? _fallback;
	private static bool _hasFallback;
	private static int _version;

	/// <summary>策略版本号；每次实际路由变化加一，供共享客户端判断是否重建连接池。</summary>
	public static int Version => Volatile.Read(ref _version);

	/// <summary>当前生效的自定义代理策略；未配置时为 <see langword="null"/>。</summary>
	public static HttpProxyPolicy? Current
	{
		get
		{
			lock (Gate)
			{
				return _current;
			}
		}
	}

	/// <summary>
	/// 在修改代理环境变量前抓取当前默认代理。必须在第一次覆盖环境变量之前调用：
	/// <see cref="HttpClient.DefaultProxy"/> 首次读取时会按当时的环境变量构造系统代理，
	/// 若等到环境已被注入后再抓取，还原的只会是注入后的快照。
	/// </summary>
	public static void CaptureFallback()
	{
		lock (Gate)
		{
			if (_current is not null || _hasFallback)
			{
				return;
			}

			_fallback = HttpClient.DefaultProxy;
			_hasFallback = true;
		}
	}

	/// <summary>安装策略；路由未变化时不改动现有连接池。</summary>
	public static void Install(HttpProxyPolicy policy)
	{
		ArgumentNullException.ThrowIfNull(policy);
		lock (Gate)
		{
			if (_current is not null && _current.SameAs(policy))
			{
				return;
			}

			if (!_hasFallback)
			{
				_fallback = HttpClient.DefaultProxy;
				_hasFallback = true;
			}

			_current = policy;
			HttpClient.DefaultProxy = new PolicyWebProxy(policy);
			Volatile.Write(ref _version, _version + 1);
		}
	}

	/// <summary>移除自定义代理并还原安装前的默认代理；未安装过时不触碰 <see cref="HttpClient.DefaultProxy"/>。</summary>
	public static void Clear()
	{
		lock (Gate)
		{
			if (_current is null)
			{
				// 只抓过 fallback、尚未安装：不触碰默认代理，丢弃提前抓取的快照。
				_fallback = null;
				_hasFallback = false;
				return;
			}

			if (_hasFallback)
			{
				HttpClient.DefaultProxy = _fallback!;
				_fallback = null;
				_hasFallback = false;
			}

			_current = null;
			Volatile.Write(ref _version, _version + 1);
		}
	}

	internal static void ResetForTests()
	{
		lock (Gate)
		{
			if (_current is not null && _hasFallback)
			{
				HttpClient.DefaultProxy = _fallback!;
			}

			_fallback = null;
			_hasFallback = false;
			_current = null;
			Volatile.Write(ref _version, _version + 1);
		}
	}
}
