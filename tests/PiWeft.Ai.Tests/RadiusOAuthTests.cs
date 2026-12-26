using PiWeft.Ai.Auth;
using Xunit;

namespace PiWeft.Ai.Tests;

public sealed class RadiusOAuthTests
{
	[Fact]
	public void CredentialsWithoutAGatewayStayUsable()
	{
		Assert.True(RadiusOAuth.IsCurrentGateway(new OAuthCredential { Access = "a", Refresh = "r" }));
		Assert.True(RadiusOAuth.IsCurrentGateway(new OAuthCredential
		{
			Access = "a",
			Refresh = "r",
			Gateway = RadiusOAuth.GatewayOrigin,
		}));
	}

	[Fact]
	public void CredentialsFromAnotherGatewayAreRejected()
	{
		Assert.False(RadiusOAuth.IsCurrentGateway(new OAuthCredential
		{
			Access = "a",
			Refresh = "r",
			Gateway = "https://other.example",
		}));
	}

	[Fact]
	public void ForeignCredentialGuardNamesBothGateways()
	{
		var error = Assert.Throws<CodexAuthException>(() => RadiusOAuth.AssertCurrentGateway(new OAuthCredential
		{
			Access = "a",
			Refresh = "r",
			Gateway = "https://other.example",
		}));

		Assert.Contains("https://other.example", error.Message);
		Assert.Contains(RadiusOAuth.GatewayOrigin, error.Message);
		Assert.Contains("Sign in to Radius again", error.Message);
	}

	[Fact]
	public async Task RefreshDoesNotSendAnotherGatewaysToken()
	{
		var refreshed = await RadiusOAuth.RefreshAsync(new OAuthCredential
		{
			Access = "a",
			Refresh = "r",
			Gateway = "https://other.example",
		}, agentDir: null);

		Assert.Null(refreshed);
	}
}
