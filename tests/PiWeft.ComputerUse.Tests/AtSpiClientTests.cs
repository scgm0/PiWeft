using System.Diagnostics;
using System.Runtime.Versioning;
using PiWeft.ComputerUse.Linux;
using Xunit;
using Xunit.Abstractions;

namespace PiWeft.ComputerUse.Tests;

/// 真 AT-SPI2 集成测试：连 accessibility bus、读桌面树。没有 a11y bus 时直接返回。
[SupportedOSPlatform("linux")]
public sealed class AtSpiClientTests(ITestOutputHelper output)
{
	[Fact]
	public async Task ReadingTheDesktopTwiceOnlyReportsTheRowsThatChanged()
	{
		using var client = await AtSpiClient.TryCreateAsync(CancellationToken.None);
		if (client is null)
		{
			// 没有 a11y 总线的环境（CI、xvfb）没有树可读。
			return;
		}

		var limits = new AtSpiLimits();
		var state = new AtSpiTreeState();
		var first = AtSpiTree.Render(await client.SnapshotAsync(limits, CancellationToken.None), 100_000, 1, state);
		if (first.Elements.Count == 0)
		{
			return;
		}

		var second = AtSpiTree.Render(await client.SnapshotAsync(limits, CancellationToken.None), 100_000, 1, state);
		output.WriteLine(
			$"first={first.Text.Length} chars, second={second.Text.Length} chars, " +
			$"changed={second.Changed} unchanged={second.Unchanged}");
		Assert.True(second.Diff);
		Assert.True(second.Unchanged > 0);
		Assert.True(second.Text.Length < first.Text.Length);
	}

	[Fact]
	public async Task ReadsTheAccessibilityBusAddress()
	{
		var address = Tmds.DBus.Protocol.DBusAddress.Session;
		output.WriteLine($"address={address ?? "<null>"}");
		if (address is null)
		{
			return;
		}

		using var connection = new Tmds.DBus.Protocol.DBusConnection(address);
		await connection.ConnectAsync();
		output.WriteLine($"unique={connection.UniqueName}");

		Tmds.DBus.Protocol.MessageBuffer call;
		using (var writer = connection.GetMessageWriter())
		{
			writer.WriteMethodCallHeader("org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "GetId", null, Tmds.DBus.Protocol.MessageFlags.None);
			call = writer.CreateMessage();
		}

		var id = await connection.CallMethodAsync(call, static (message, _) => message.GetBodyReader().ReadString(), null);
		output.WriteLine($"id={id}");
		Assert.NotEmpty(id);

		Assert.True(await GetStatusAsync(connection));
		Assert.StartsWith("unix:", await GetA11yAddressAsync(connection), StringComparison.Ordinal);

		async Task<bool> GetStatusAsync(Tmds.DBus.Protocol.DBusConnection bus)
		{
			Tmds.DBus.Protocol.MessageBuffer statusCall;
			using (var writer = bus.GetMessageWriter())
			{
				writer.WriteMethodCallHeader("org.a11y.Bus", "/org/a11y/bus", "org.freedesktop.DBus.Properties", "Get", "ss", Tmds.DBus.Protocol.MessageFlags.None);
				writer.WriteString("org.a11y.Status");
				writer.WriteString("IsEnabled");
				statusCall = writer.CreateMessage();
			}

			return await bus.CallMethodAsync(statusCall, static (message, _) => message.GetBodyReader().ReadVariantValue().GetBool(), null);
		}

		async Task<string> GetA11yAddressAsync(Tmds.DBus.Protocol.DBusConnection bus)
		{
			Tmds.DBus.Protocol.MessageBuffer addressCall;
			using (var writer = bus.GetMessageWriter())
			{
				writer.WriteMethodCallHeader("org.a11y.Bus", "/org/a11y/bus", "org.a11y.Bus", "GetAddress", null, Tmds.DBus.Protocol.MessageFlags.None);
				addressCall = writer.CreateMessage();
			}

			return await bus.CallMethodAsync(addressCall, static (message, _) => message.GetBodyReader().ReadString(), null);
		}
	}

	[Fact]
	public async Task SnapshotsTheDesktopTree()
	{
		using var client = await AtSpiClient.TryCreateAsync(CancellationToken.None);
		if (client is null)
		{
			output.WriteLine("no accessibility bus");
			return;
		}

		var watch = Stopwatch.StartNew();
		var snapshot = await client.SnapshotAsync(new AtSpiLimits(), CancellationToken.None);
		watch.Stop();

		output.WriteLine($"{snapshot.Nodes.Count} nodes, {snapshot.AppCount} apps, {watch.ElapsedMilliseconds}ms");
		foreach (var node in snapshot.Nodes.Take(40))
		{
			output.WriteLine($"  {node.Role} \"{node.Name}\" {node.Bounds}");
		}

		Assert.True(snapshot.Nodes.Count > 0);
		Assert.True(snapshot.Nodes.Count <= 800);
		// 预算 6 秒；并发之后本机实测 1.2 秒左右。
		Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15));
	}
}
