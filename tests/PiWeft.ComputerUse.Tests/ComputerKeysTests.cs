using Xunit;

namespace PiWeft.ComputerUse.Tests;

public sealed class ComputerKeysTests
{
	[Fact]
	public void SplitsAChordIntoModifiersAndTheLastKey()
	{
		var chord = ComputerKeys.Parse("Ctrl+Shift+A");

		Assert.Equal(["Ctrl", "Shift"], chord.Modifiers);
		Assert.Equal("A", chord.Key);
	}

	[Fact]
	public void TreatsASingleKeyAsAChordWithoutModifiers()
	{
		var chord = ComputerKeys.Parse("Enter");

		Assert.Empty(chord.Modifiers);
		Assert.Equal("Enter", chord.Key);
	}

	[Fact]
	public void RejectsAnEmptyKey()
	{
		Assert.Throws<ComputerException>(() => ComputerKeys.Parse("   "));
	}

	[Fact]
	public void KeepsPlusAsTheMainKey()
	{
		var chord = ComputerKeys.Parse("Ctrl++");

		Assert.Equal(["Ctrl"], chord.Modifiers);
		Assert.Equal("+", chord.Key);
	}

	[Fact]
	public void RejectsAMisspelledModifierAtParseTime()
	{
		var error = Assert.Throws<ComputerException>(() => ComputerKeys.Parse("Ctrk+A"));

		Assert.Contains("不认识的修饰键", error.Message, StringComparison.Ordinal);
	}

	[Fact]
	public void RejectsAChordWithoutAMainKey()
	{
		var error = Assert.Throws<ComputerException>(() => ComputerKeys.Parse("Ctrl+Shift"));

		Assert.Contains("还缺一个主键", error.Message, StringComparison.Ordinal);
	}

	[Theory]
	[InlineData("enter", "Return")]
	[InlineData("pageup", "Prior")]
	[InlineData("pagedown", "Next")]
	[InlineData("backspace", "BackSpace")]
	public void MapsNamesToX11Keysyms(string key, string keysym)
	{
		Assert.Contains(keysym, ComputerKeys.X11Names(key));
	}

	[Fact]
	public void FallsBackToTheRawNameForX11()
	{
		Assert.Equal(["y"], ComputerKeys.X11Names("y"));
	}

	[Theory]
	[InlineData("enter", 0x0D)]
	[InlineData("pagedown", 0x22)]
	[InlineData("f12", 0x7B)]
	public void MapsNamesToWindowsVirtualKeys(string key, int expected)
	{
		Assert.Equal((ushort)expected, ComputerKeys.WindowsVirtualKey(key));
	}

	[Fact]
	public void MapsSingleLettersToUppercaseVirtualKeys()
	{
		Assert.Equal((ushort)'A', ComputerKeys.WindowsVirtualKey("a"));
		Assert.Equal((ushort)'7', ComputerKeys.WindowsVirtualKey("7"));
	}

	[Theory]
	[InlineData("enter", 0x24)]
	[InlineData("backspace", 0x33)]
	[InlineData("pagedown", 0x79)]
	public void MapsNamesToMacKeycodes(string key, int expected)
	{
		Assert.Equal((ushort)expected, ComputerKeys.MacKeycode(key));
	}

	[Fact]
	public void MapsLettersToMacKeycodes()
	{
		Assert.Equal((ushort)0x00, ComputerKeys.MacKeycode("a"));
		Assert.Equal((ushort)0x11, ComputerKeys.MacKeycode("T"));
	}

	[Fact]
	public void RejectsUnknownKeys()
	{
		Assert.Throws<ComputerException>(() => ComputerKeys.WindowsVirtualKey("Hyper"));
		Assert.Throws<ComputerException>(() => ComputerKeys.MacKeycode("Hyper"));
	}

	[Theory]
	[InlineData("ctrl", 1UL << 18)]
	[InlineData("shift", 1UL << 17)]
	[InlineData("alt", 1UL << 19)]
	[InlineData("cmd", 1UL << 20)]
	public void MapsModifiersToMacFlags(string modifier, ulong flags)
	{
		Assert.Equal(flags, ComputerKeys.MacFlags(modifier));
	}
}
