using System.Text.Json.Nodes;
using PiWeft.Ai;
using Xunit;

namespace PiWeft.Ai.Tests;

public class ToolJsonTests
{
	[Fact]
	public void CachingParametersJsonDoesNotChangeRecordEquality()
	{
		var parameters = new JsonObject { ["type"] = "object" };
		var left = new Tool { Name = "read", Description = "Read a file", Parameters = parameters };
		var right = new Tool { Name = "read", Description = "Read a file", Parameters = parameters };

		Assert.Equal(left, right);

		// 缓存字段如果是记录实例字段，第一次读 ParametersJson 会让两个相等记录变得不相等。
		Assert.Equal("{\"type\":\"object\"}", left.ParametersJson);
		Assert.Equal(left, right);
		Assert.Equal(left.GetHashCode(), right.GetHashCode());
	}
}
