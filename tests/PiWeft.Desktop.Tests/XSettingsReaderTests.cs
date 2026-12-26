using System.Buffers.Binary;
using System.Text;
using Xunit;

namespace PiWeft.Desktop.Tests;

public sealed class XSettingsReaderTests
{
	[Fact]
	public void ReadsEnableAnimationInBothByteOrders()
	{
		var little = Build(bigEndian: false, (0, "Net/EnableAnimation", IntegerBody(0, bigEndian: false)));
		Assert.False(XSettingsReader.ReadEnableAnimation(little));

		var big = Build(bigEndian: true, (0, "Net/EnableAnimation", IntegerBody(1, bigEndian: true)));
		Assert.True(XSettingsReader.ReadEnableAnimation(big));
	}

	[Fact]
	public void SkipsOtherSettingsAndFindsTargetAfterStringAndColor()
	{
		var property = Build(bigEndian: false,
			(2, "Net/Color", ColorBody()),
			(1, "GTK/FontName", StringBody("Monospace", bigEndian: false, padding: 2)),
			(0, "Net/EnableAnimation", IntegerBody(0, bigEndian: false)));

		Assert.False(XSettingsReader.ReadEnableAnimation(property));
	}

	[Fact]
	public void StringBoolValuesAreComparedCaseInsensitively()
	{
		var upper = Build(bigEndian: false, (1, "Net/EnableAnimation", StringBody("False", bigEndian: false, padding: 0)));
		Assert.False(XSettingsReader.ReadEnableAnimation(upper));

		var padded = Build(bigEndian: false, (1, "Net/EnableAnimation", StringBody(" false\n", bigEndian: false, padding: 0)));
		Assert.False(XSettingsReader.ReadEnableAnimation(padded));

		var enabled = Build(bigEndian: false, (1, "Net/EnableAnimation", StringBody("TRUE", bigEndian: false, padding: 0)));
		Assert.True(XSettingsReader.ReadEnableAnimation(enabled));
	}

	[Fact]
	public void MissingSettingReturnsNull()
	{
		var property = Build(bigEndian: false,
			(0, "Net/ThemeName", IntegerBody(1, bigEndian: false)));
		Assert.Null(XSettingsReader.ReadEnableAnimation(property));
		Assert.Null(XSettingsReader.ReadEnableAnimation([]));
	}

	[Theory]
	[MemberData(nameof(InvalidProperties))]
	public void MalformedOrTruncatedPropertiesReturnNull(byte[] property)
	{
		Assert.Null(XSettingsReader.ReadEnableAnimation(property));
	}

	public static TheoryData<byte[]> InvalidProperties()
	{
		var valid = Build(bigEndian: false, (0, "Net/EnableAnimation", IntegerBody(0, bigEndian: false)));
		var truncated = valid[..^1];
		var badOrder = valid.ToArray();
		badOrder[0] = 2;
		var hugeCount = valid.ToArray();
		BinaryPrimitives.WriteUInt32LittleEndian(hugeCount.AsSpan(8), uint.MaxValue);
		var badType = Build(bigEndian: false, (3, "Net/EnableAnimation", IntegerBody(0, bigEndian: false)));
		var data = new TheoryData<byte[]>();
		foreach (var item in new[] { truncated, badOrder, hugeCount, badType }) data.Add(item);
		return data;
	}

	private static byte[] Build(bool bigEndian, params (byte Type, string Name, byte[] Body)[] settings)
	{
		var result = new List<byte>(64);
		result.AddRange(new byte[12]);
		result[0] = (byte)(bigEndian ? 1 : 0);
		WriteU32(result, 4, 7, bigEndian);
		WriteU32(result, 8, (uint)settings.Length, bigEndian);
		foreach (var (type, name, body) in settings)
		{
			var nameBytes = Encoding.ASCII.GetBytes(name);
			result.Add(type);
			result.Add(0);
			WriteU16(result, nameBytes.Length, bigEndian);
			result.AddRange(nameBytes);
			PadToFour(result);
			WriteU32(result, 99, bigEndian); // last-change-serial
			result.AddRange(body);
		}
		return result.ToArray();
	}

	private static byte[] IntegerBody(uint value, bool bigEndian)
	{
		var body = new byte[4];
		if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(body, value);
		else BinaryPrimitives.WriteUInt32LittleEndian(body, value);
		return body;
	}

	private static byte[] StringBody(string value, bool bigEndian, int padding)
	{
		var result = new List<byte>();
		WriteU32(result, (uint)Encoding.ASCII.GetByteCount(value), bigEndian);
		result.AddRange(Encoding.ASCII.GetBytes(value));
		for (var index = 0; index < padding; index++) result.Add(0);
		PadToFour(result);
		return result.ToArray();
	}

	private static byte[] ColorBody() => new byte[8];

	private static void WriteU16(List<byte> target, int value, bool bigEndian)
	{
		var buffer = new byte[2];
		if (bigEndian) BinaryPrimitives.WriteUInt16BigEndian(buffer, (ushort)value);
		else BinaryPrimitives.WriteUInt16LittleEndian(buffer, (ushort)value);
		target.AddRange(buffer);
	}

	private static void WriteU32(List<byte> target, int offset, uint value, bool bigEndian)
	{
		var buffer = new byte[4];
		if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(buffer, value);
		else BinaryPrimitives.WriteUInt32LittleEndian(buffer, value);
		if (offset == target.Count)
		{
			target.AddRange(buffer);
			return;
		}
		for (var index = 0; index < 4; index++) target[offset + index] = buffer[index];
	}

	private static void WriteU32(List<byte> target, uint value, bool bigEndian) => WriteU32(target, target.Count, value, bigEndian);

	private static void PadToFour(List<byte> target)
	{
		while (target.Count % 4 != 0) target.Add(0);
	}
}
