using Xunit;

namespace PiWeft.Desktop.Tests;

public sealed class UserFileReferenceTests
{
	[Fact]
	public void QuotedAndUnquotedReferencesBecomeShortLabelsInOrder()
	{
		const string text = "先看 @\"src/App.cs\"，再看 @docs/guide.md 和 @\"/tmp/My Docs/spec.pdf\"。";
		var references = UserFileReferences.Parse(text);

		Assert.Equal(3, references.Count);
		Assert.Equal("App.cs", references[0].Label);
		Assert.Equal("guide.md", references[1].Label);
		Assert.Equal("spec.pdf", references[2].Label);
		Assert.Equal("/tmp/My Docs/spec.pdf", references[2].Path);
		Assert.False(references[2].IsDirectory);
	}

	[Fact]
	public void QuotedReferenceUnescapesBackslashesAndQuotes()
	{
		var references = UserFileReferences.Parse("@\"C:\\\\Users\\\\Me\\\\a\\\"b.txt\"");

		var reference = Assert.Single(references);
		Assert.Equal("C:\\Users\\Me\\a\"b.txt", reference.Path);
		Assert.Equal("a\"b.txt", reference.Label);
	}

	[Fact]
	public void DirectoryReferenceKeepsItsTrailingSlashInTheLabel()
	{
		var references = UserFileReferences.Parse("看 @docs/ 和 @\"src/components/\"。");
		Assert.Equal(2, references.Count);
		Assert.True(references[0].IsDirectory);
		Assert.Equal("docs/", references[0].Label);
		Assert.True(references[1].IsDirectory);
		Assert.Equal("components/", references[1].Label);
	}

	[Fact]
	public void UrlsInlineCodeAndFencedCodeAreNotReferences()
	{
		const string text = """
			行内 `@fake/inline.cs` 不解析；
			```ts
			import pkg from "@scope/pkg";
			const path = "@fake/file.txt";
			```
			https://example.com/@user/repo 也不解析；
			@scope/pkg 不是路径；
			@README.md 是文件。
			""";
		var reference = Assert.Single(UserFileReferences.Parse(text));
		Assert.Equal("README.md", reference.Label);
	}

	[Fact]
	public void UnquotedReferencesCanFollowChineseTextWithoutASpace()
	{
		var reference = Assert.Single(UserFileReferences.Parse("看@docs/。"));
		Assert.Equal("docs/", reference.Label);
		Assert.Empty(UserFileReferences.Parse("user@example.com"));
		Assert.Empty(UserFileReferences.Parse("看 @https://example.com/a"));
	}

	[Fact]
	public void ChineseSentencePunctuationEndsAnUnquotedReference()
	{
		// 中文正文常紧贴路径书写：全角标点不属于路径，不能把后面的句子吞进 chip 标签。
		var reference = Assert.Single(UserFileReferences.Parse("请参考 @docs/，然后继续"));
		Assert.Equal("docs/", reference.Label);
		Assert.Equal("docs/", reference.Path);

		reference = Assert.Single(UserFileReferences.Parse("看 @/tmp/app.cs。再看别的"));
		Assert.Equal("app.cs", reference.Label);
		Assert.Equal("/tmp/app.cs", reference.Path);
	}

	[Fact]
	public void MissingReferencesAreFlaggedAgainstTheWorkingDirectory()
	{
		var root = Path.Combine(Path.GetTempPath(), "pi-refs-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(Path.Combine(root, "docs"));
		try
		{
			File.WriteAllText(Path.Combine(root, "existing.md"), string.Empty);
			var references = UserFileReferences.Parse(
				"看 @existing.md、@missing.md、@docs/、@missing-dir/ 和 @existing.md:12", root);

			Assert.Equal(5, references.Count);
			Assert.False(references[0].Missing);
			Assert.True(references[1].Missing);
			Assert.False(references[2].Missing);
			Assert.True(references[3].Missing);
			// 带行号后缀的引用先去掉后缀再查磁盘。
			Assert.False(references[4].Missing);
			Assert.All(UserFileReferences.Parse("@missing.md"), item => Assert.False(item.Missing));
		}
		finally
		{
			TempDirectory.Delete(root);
		}
	}

	[Fact]
	public void MissingReferenceHintAppendsTheWarning()
	{
		var missing = new UserFileReference("missing.md", "missing.md", false, 0, 10) { Missing = true };
		var hint = UserReferenceRichText.HintFor(missing, "/tmp", null);

		Assert.Contains("missing.md", hint);
		Assert.Contains(Strings.FileReferenceMissing, hint);
		var existing = missing with { Missing = false };
		Assert.Equal("/tmp/missing.md", UserReferenceRichText.HintFor(existing, "/tmp", null));
	}

	[Fact]
	public void UrlProtectionStopsAtChinesePunctuation()
	{
		var text = "看 https://example.com，@docs/。";
		var reference = Assert.Single(UserFileReferences.Parse(text));
		Assert.Equal("docs/", reference.Path);
		Assert.Equal(text.IndexOf('@'), reference.Start);

		var commands = UserCommandReferences.Parse("看 https://example.com，/plan 继续", new HashSet<string> { "plan" });
		Assert.Equal("plan", Assert.Single(commands).Name);
	}
}
