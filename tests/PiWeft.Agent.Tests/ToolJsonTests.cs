using System.Text.Json.Nodes;
using PiWeft.Agent;
using Xunit;

namespace PiWeft.Agent.Tests;

public class ToolJsonTests
{
	[Fact]
	public void CachingParametersJsonDoesNotChangeRecordEquality()
	{
		var parameters = new JsonObject { ["type"] = "object" };
		Func<AgentToolInvocation, Task<AgentToolResult>> execute =
			static _ => Task.FromResult(AgentToolResult.Text("ok"));
		var left = new AgentTool { Name = "read", Label = "read", Description = "Read a file", Parameters = parameters, Execute = execute };
		var right = new AgentTool { Name = "read", Label = "read", Description = "Read a file", Parameters = parameters, Execute = execute };

		Assert.Equal(left, right);
		Assert.Equal("{\"type\":\"object\"}", left.ParametersJson);
		Assert.Equal(left, right);
		Assert.Equal(left.GetHashCode(), right.GetHashCode());
	}
}
