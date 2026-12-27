using PiWeft.Desktop;
using Xunit;

namespace PiWeft.Desktop.Tests;

public sealed class AppFontCacheTests
{
	[Fact]
	public void EnsureCacheFileMatchesRebuildsMissingEmptyAndTruncatedFiles()
	{
		var directory = Path.Combine(Path.GetTempPath(), "piweft-font-cache-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(directory);
		try
		{
			var path = Path.Combine(directory, "font.ttf");
			byte[] expected = [1, 2, 3, 4, 5];

			Assert.True(AppFonts.EnsureCacheFileMatches(path, expected.Length, () => new MemoryStream(expected)));
			Assert.Equal(expected, File.ReadAllBytes(path));

			// 完好文件不该再读内嵌源。
			Assert.False(AppFonts.EnsureCacheFileMatches(path, expected.Length, () => throw new InvalidOperationException("不应读取源")));

			File.WriteAllBytes(path, []);
			Assert.True(AppFonts.EnsureCacheFileMatches(path, expected.Length, () => new MemoryStream(expected)));
			Assert.Equal(expected, File.ReadAllBytes(path));

			File.WriteAllBytes(path, [9, 9]);
			Assert.True(AppFonts.EnsureCacheFileMatches(path, expected.Length, () => new MemoryStream(expected)));
			Assert.Equal(expected, File.ReadAllBytes(path));

			var remaining = Directory.GetFiles(directory);
			Assert.Single(remaining);
			Assert.Equal("font.ttf", Path.GetFileName(remaining[0]));
		}
		finally
		{
			Directory.Delete(directory, recursive: true);
		}
	}
}
