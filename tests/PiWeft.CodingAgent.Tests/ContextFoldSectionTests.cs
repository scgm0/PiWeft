using PiWeft.CodingAgent.ContextFold;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

/// 摘要里引擎维护的段落共用同一套解析与剥离规则，不重复、不越界删到下一段。
public sealed class ContextFoldSectionTests
{
	[Fact]
	public void MarkerSectionsParseAndStripOnlyTheirBulletBlock()
	{
		var anchors = FoldAnchors.Marker + "\n- m00005: \"keep constraint: exact\"\n- broken\n- m00007: \"still here\"";
		var files = FoldFiles.Marker + "\n- read: src/A.cs\n- modified: src/B.cs";
		var summary = "before\n" + files + "\n\nmiddle\n" + anchors + "\nafter";

		Assert.Equal(["- read: src/A.cs", "- modified: src/B.cs"], FoldFiles.Parse(summary));
		Assert.Equal(2, FoldAnchors.Parse(summary).Count);
		Assert.Equal("keep constraint: exact", FoldAnchors.Parse(summary)[0].Text);

		var filesStripped = FoldFiles.Strip(summary);
		Assert.DoesNotContain(FoldFiles.Marker, filesStripped, StringComparison.Ordinal);
		Assert.Contains(FoldAnchors.Marker, filesStripped, StringComparison.Ordinal);
		Assert.StartsWith("before\n", filesStripped, StringComparison.Ordinal);
		Assert.EndsWith("after", filesStripped, StringComparison.Ordinal);

		var anchorsStripped = FoldAnchors.Strip(summary);
		Assert.DoesNotContain(FoldAnchors.Marker, anchorsStripped, StringComparison.Ordinal);
		Assert.Contains(FoldFiles.Marker, anchorsStripped, StringComparison.Ordinal);
		Assert.EndsWith("after", anchorsStripped, StringComparison.Ordinal);
	}

	[Fact]
	public void MediaSectionStripsOnEmptyRefsAndKeepsTrailingText()
	{
		var summary = "before\n" + FoldMediaRefs.Marker + "\n- [image: m00003]\n- [image: m00004]\nnot a bullet";

		Assert.Equal(["[image: m00003]", "[image: m00004]"], FoldMediaRefs.Parse(summary));
		var applied = FoldMediaRefs.Apply(summary, []);
		Assert.DoesNotContain(FoldMediaRefs.Marker, applied, StringComparison.Ordinal);
		Assert.DoesNotContain("[image:", applied, StringComparison.Ordinal);
		Assert.Contains("not a bullet", applied, StringComparison.Ordinal);
	}

	[Fact]
	public void ObjectivesMergeInheritedLinesWithoutDuplicates()
	{
		var merged = FoldObjectives.Apply(
			"body\nOpen objectives: finish parser",
			["Open objectives: finish parser", "Open objectives: add tests"],
			out var carried);

		Assert.Equal(1, carried);
		Assert.Equal("body\n\nOpen objectives: finish parser\nOpen objectives: add tests", merged);
		Assert.Equal(2, FoldObjectives.Parse(merged).Count);
	}
}
