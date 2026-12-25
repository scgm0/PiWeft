using System.Net;
using System.Net.Http;

namespace PiWeft.Ai.Providers;

/// <summary>
/// 共享模型客户端的路由层：策略版本变化后换用新的连接池，避免旧代理连接被继续复用。
/// </summary>
internal sealed class ProxyRoutingHandler : HttpMessageHandler
{
	private readonly Lock _gate = new();
	private Pool? _current;
	private bool _disposed;

	protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);

		// 热路径无锁：策略版本号不变时直接复用当前连接池。
		while (true)
		{
			var pool = Volatile.Read(ref _current);
			if (pool is null || pool.Version != HttpProxyRuntime.Version)
			{
				pool = GetOrCreatePool();
			}

			if (pool.TryAcquire())
			{
				return SendWithPoolAsync(pool, request, cancellationToken);
			}
		}
	}

	// 请求拿到响应头后才算释放池引用；旧池的 handler.Dispose 不会中断已经开始读取的响应流。
	private static async Task<HttpResponseMessage> SendWithPoolAsync(
		Pool pool,
		HttpRequestMessage request,
		CancellationToken cancellationToken)
	{
		try
		{
			return await pool.Invoker.SendAsync(request, cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			pool.Release();
		}
	}

	private Pool GetOrCreatePool()
	{
		lock (_gate)
		{
			ObjectDisposedException.ThrowIf(_disposed, this);
			var pool = Volatile.Read(ref _current);
			var version = HttpProxyRuntime.Version;
			if (pool is not null && pool.Version == version)
			{
				return pool;
			}

			pool?.Retire();
			pool = new Pool(version, CreateInvoker());
			Volatile.Write(ref _current, pool);
			return pool;
		}
	}

	protected override void Dispose(bool disposing)
	{
		if (disposing)
		{
			lock (_gate)
			{
				Volatile.Write(ref _disposed, true);
				var pool = Volatile.Read(ref _current);
				Volatile.Write(ref _current, null);
				pool?.Retire();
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

	private sealed class Pool(int version, HttpMessageInvoker invoker)
	{
		private int _active;
		private int _retired;
		private int _disposed;

		public int Version { get; } = version;

		public HttpMessageInvoker Invoker { get; } = invoker;

		public bool TryAcquire()
		{
			Interlocked.Increment(ref _active);
			if (Volatile.Read(ref _retired) == 0)
			{
				return true;
			}

			Release();
			return false;
		}

		public void Release()
		{
			if (Interlocked.Decrement(ref _active) == 0 && Volatile.Read(ref _retired) != 0)
			{
				DisposeInvoker();
			}
		}

		public void Retire()
		{
			Volatile.Write(ref _retired, 1);
			if (Volatile.Read(ref _active) == 0)
			{
				DisposeInvoker();
			}
		}

		private void DisposeInvoker()
		{
			if (Interlocked.Exchange(ref _disposed, 1) == 0)
			{
				Invoker.Dispose();
			}
		}
	}
}
