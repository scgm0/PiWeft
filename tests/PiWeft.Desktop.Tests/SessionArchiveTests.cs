using PiWeft.Desktop;
using Xunit;

namespace PiWeft.Desktop.Tests;

public sealed class SessionArchiveTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-archive-" + Guid.NewGuid().ToString("N")[..8]);

	public SessionArchiveTests() => Directory.CreateDirectory(_root);

	public void Dispose()
	{
		try
		{
			Directory.Delete(_root, recursive: true);
		}
		catch (IOException)
		{
		}
	}

	[Fact]
	public void RestoreBringsBackChildrenFromTheManifest()
	{
		var project = Path.Combine(_root, "project");
		var other = Path.Combine(_root, "other");
		Directory.CreateDirectory(project);
		Directory.CreateDirectory(other);
		var parent = Path.Combine(project, "parent.jsonl");
		var child = Path.Combine(other, "child.jsonl");
		File.WriteAllText(parent, "{}" + Environment.NewLine);
		File.WriteAllText(child, "{}" + Environment.NewLine);

		var catalog = new SessionCatalog();
		var parentTrash = catalog.Delete(parent);
		catalog.Delete(child);
		SessionArchive.Write(parentTrash, [child]);

		var restored = catalog.Restore(parentTrash);

		Assert.Equal(Path.GetFullPath(parent), Path.GetFullPath(restored));
		Assert.True(File.Exists(parent));
		Assert.True(File.Exists(child));
		Assert.False(File.Exists(SessionArchive.ManifestPath(parentTrash)));
		Assert.False(File.Exists(SessionArchive.TrashPathFor(child)));
	}

	[Fact]
	public void RestoreIgnoresAStaleChildEntry()
	{
		var project = Path.Combine(_root, "project");
		var other = Path.Combine(_root, "other");
		Directory.CreateDirectory(project);
		Directory.CreateDirectory(other);
		var parent = Path.Combine(project, "parent.jsonl");
		var child = Path.Combine(other, "child.jsonl");
		File.WriteAllText(parent, "{}" + Environment.NewLine);
		File.WriteAllText(child, "{}" + Environment.NewLine);

		var catalog = new SessionCatalog();
		var parentTrash = catalog.Delete(parent);
		var childTrash = catalog.Delete(child);
		SessionArchive.Write(parentTrash, [child]);
		// 子会话已经被单独恢复：清单里的条目还在，但不能挡住父会话。
		File.Move(childTrash, child, overwrite: true);

		catalog.Restore(parentTrash);

		Assert.True(File.Exists(parent));
		Assert.True(File.Exists(child));
	}
}
