using PiWeft.CodingAgent.ContextFold;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

public class FoldIntegrityTests
{
	[Fact]
	public void CascadeWithdrawalRechecksEveryPairOfARemovedMessage()
	{
		var call = new FoldItem { Id = "call", ToolCallIds = ["c1", "c2"] };
		var first = new FoldItem { Id = "first", ToolCallId = "c1" };
		var second = new FoldItem { Id = "second", ToolCallId = "c2" };
		FoldItem[] items = [call, first, second];

		// 第一对切开后撤回 call；第二对必须在同一次调用里跟着重查。
		var withdrawn = FoldIntegrity.ComputeWithdrawals(
			items,
			new HashSet<string>(["call", "second"], StringComparer.Ordinal),
			new HashSet<string>(StringComparer.Ordinal));

		Assert.Equal(new HashSet<string>(["call", "first", "second"], StringComparer.Ordinal), withdrawn);
	}
}
