using System.Text.Json.Nodes;
using PiWeft.CodingAgent.Settings;

namespace PiWeft.Desktop;

/// <summary>
/// 读写全局 <c>settings.json</c> 的 <c>httpProxy</c> 与 <c>httpProxyBypass</c>。
/// 只动这两个键，其余配置原样保留；项目层同名键读取时就不参与，避免仓库劫持流量。
/// </summary>
internal static class NetworkProxySettingsWriter
{
	public static (string? Proxy, string? Bypass) Load(string agentDir) =>
		(CodingAgentSettings.GlobalHttpProxy(agentDir), CodingAgentSettings.GlobalHttpProxyBypass(agentDir));

	public static bool TrySave(string agentDir, string? proxyUrl, string? bypass, out string error) =>
		TryWrite(agentDir, root =>
		{
			SetOrRemove(root, "httpProxy", proxyUrl);
			SetOrRemove(root, "httpProxyBypass", bypass);
		}, out error);

	public static bool TryClear(string agentDir, out string error)
	{
		error = string.Empty;
		try
		{
			var store = new ConfigurationStore(agentDir, agentDir);
			var document = store.Read(ConfigFile.Settings);
			if (document.Error is not null)
			{
				error = document.Error;
				return false;
			}

			var root = document.Parse();
			var removedProxy = root.Remove("httpProxy");
			var removedBypass = root.Remove("httpProxyBypass");
			if (!removedProxy && !removedBypass)
			{
				return true;
			}

			store.Save(document, root);
			return true;
		}
		catch (Exception exception) when (exception is ConfigurationConflictException
			or ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException)
		{
			error = exception.Message;
			return false;
		}
	}

	private static bool TryWrite(string agentDir, Action<JsonObject> mutate, out string error)
	{
		error = string.Empty;
		try
		{
			var store = new ConfigurationStore(agentDir, agentDir);
			var document = store.Read(ConfigFile.Settings);
			if (document.Error is not null)
			{
				error = document.Error;
				return false;
			}

			var root = document.Parse();
			mutate(root);
			store.Save(document, root);
			return true;
		}
		catch (Exception exception) when (exception is ConfigurationConflictException
			or ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException)
		{
			error = exception.Message;
			return false;
		}
	}

	private static void SetOrRemove(JsonObject root, string key, string? value)
	{
		if (string.IsNullOrWhiteSpace(value))
		{
			root.Remove(key);
		}
		else
		{
			root[key] = value.Trim();
		}
	}
}
