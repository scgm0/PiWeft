using System.Text.Json.Nodes;
using PiWeft.CodingAgent.Settings;

namespace PiWeft.Desktop;

/// <summary>
/// 读写全局 <c>settings.json</c> 的 <c>contextFold</c> 段。设置页只改这一个键，
/// 项目层的 <c>.pi/settings.json</c> 保持原样；读取时忽略项目层，避免 UI 显示一个
/// 当前会话并不生效的合并值。
/// </summary>
internal static class ContextFoldSettingsWriter
{
	public static ContextFoldSettings Load(string agentDir) =>
		CodingAgentSettings.Load(agentDir, agentDir, includeProject: false).ContextFold;

	public static bool TrySet(string agentDir, string key, JsonNode? value, out string error) =>
		TryWrite(agentDir, folder =>
		{
			if (value is null)
			{
				folder.Remove(key);
			}
			else
			{
				folder[key] = value;
			}
		}, out error);

	public static bool TryReset(string agentDir, out string error)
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
			root.Remove("contextFold");
			store.Save(document, root.ToJsonString(ConfigurationStore.WriteOptions));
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
			if (root["contextFold"] is not JsonObject folder)
			{
				folder = [];
				root["contextFold"] = folder;
			}

			mutate(folder);
			if (folder.Count == 0)
			{
				root.Remove("contextFold");
			}

			store.Save(document, root.ToJsonString(ConfigurationStore.WriteOptions));
			return true;
		}
		catch (Exception exception) when (exception is ConfigurationConflictException
			or ArgumentException or IOException or UnauthorizedAccessException or InvalidOperationException)
		{
			error = exception.Message;
			return false;
		}
	}
}
