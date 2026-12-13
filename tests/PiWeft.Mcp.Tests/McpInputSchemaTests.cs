using System.Text.Json.Nodes;
using Xunit;

namespace PiWeft.Mcp.Tests;

public class McpInputSchemaTests
{
	private static JsonObject Schema(params (string Name, JsonObject Property)[] properties)
	{
		var node = new JsonObject();
		foreach (var (name, property) in properties) node[name] = property;
		return new JsonObject
		{
			["type"] = "object",
			["properties"] = node,
		};
	}

	[Fact]
	public void Declarable_AcceptsProviderSafeNamesNestedAndInsideEnums()
	{
		var schema = new JsonObject
		{
			["type"] = "object",
			["properties"] = new JsonObject
			{
				["query"] = new JsonObject { ["type"] = "string" },
				["filter"] = new JsonObject
				{
					["type"] = "object",
					["properties"] = new JsonObject
					{
						["field_name"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("a", "b") },
					},
				},
			},
			["$defs"] = new JsonObject
			{
				["note"] = new JsonObject { ["type"] = "string", ["examples"] = new JsonArray("x") },
			},
		};

		Assert.True(McpInputSchema.IsDeclarable(schema));
	}

	[Fact]
	public void Declarable_RejectsNamesProvidersRefuse()
	{
		Assert.False(McpInputSchema.IsDeclarable(Schema(("$vectorSearch", new JsonObject { ["type"] = "string" }))));
		Assert.False(McpInputSchema.IsDeclarable(Schema(("StartTime<", new JsonObject { ["type"] = "string" }))));
		Assert.False(McpInputSchema.IsDeclarable(Schema((new string('a', 65), new JsonObject { ["type"] = "string" }))));
	}

	[Fact]
	public void Declarable_ChecksNestedProperties()
	{
		var schema = Schema(("outer", new JsonObject
		{
			["type"] = "object",
			["properties"] = new JsonObject { ["bad name"] = new JsonObject { ["type"] = "string" } },
		}));

		Assert.False(McpInputSchema.IsDeclarable(schema));
	}
}
