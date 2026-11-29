using System.Text.Json.Nodes;
using PiWeft.Cli;

namespace PiWeft.Desktop;

/// <summary>
/// 归档旁挂清单：父会话归档时把一起收走的关联子会话原始路径写在旁边，
/// 恢复父会话时按清单把子会话一起搬回来。清单不放进会话目录，避免被当成会话列出。
/// </summary>
internal static class SessionArchive
{
	private const string ManifestSuffix = ".archive.json";

	public static string ManifestPath(string parentTrashPath) => parentTrashPath + ManifestSuffix;

	public static string TrashPathFor(string originalPath)
	{
		var directory = Path.GetDirectoryName(Path.GetFullPath(originalPath))
			?? throw new InvalidOperationException($"路径没有父目录：{originalPath}");
		return Path.Combine(directory, ".trash", Path.GetFileName(originalPath));
	}

	public static void Write(string parentTrashPath, IEnumerable<string> childOriginalPaths)
	{
		var children = childOriginalPaths
			.Select(Path.GetFullPath)
			.Distinct(StringComparer.Ordinal)
			.ToArray();
		if (children.Length == 0)
		{
			return;
		}

		var manifest = ManifestPath(parentTrashPath);
		var root = new JsonObject
		{
			["children"] = new JsonArray([.. children.Select(static path => (JsonNode?)JsonValue.Create(path))]),
		};
		var temporary = manifest + ".tmp";
		File.WriteAllText(temporary, root.ToJsonString());
		File.Move(temporary, manifest, overwrite: true);
	}

	public static IReadOnlyList<string> Read(string parentTrashPath)
	{
		var manifest = ManifestPath(parentTrashPath);
		try
		{
			if (!File.Exists(manifest) ||
				JsonNode.Parse(File.ReadAllText(manifest)) is not JsonObject root ||
				root["children"] is not JsonArray children)
			{
				return [];
			}

			var result = new List<string>(children.Count);
			foreach (var child in children)
			{
				if (child is JsonValue value && value.TryGetValue<string>(out var path) && path.Length > 0)
				{
					result.Add(path);
				}
			}

			return result;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
		{
			return [];
		}
	}

	public static void Delete(string parentTrashPath)
	{
		try
		{
			File.Delete(ManifestPath(parentTrashPath));
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			AppLog.Failure(AppLog.For<SessionCatalog>(), "Delete archive manifest", ex);
		}
	}
}
