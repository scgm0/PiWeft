namespace PiWeft.Ai.Auth;

/// <summary>
/// 应用凭据级模型过滤：OAuth 账号目录只开放对应模型，OpenAI ChatGPT 令牌不能调用分类器。
/// </summary>
public static class CredentialModelFilter
{
	/// <summary>凭据允许使用该模型；缺失凭据或非 OAuth 凭据时不限制。</summary>
	public static bool Allows(Model model, OAuthCredential? credential)
	{
		if (credential is null || !string.Equals(credential.Type, "oauth", StringComparison.Ordinal))
		{
			return true;
		}

		if (string.Equals(model.Provider, "openai", StringComparison.Ordinal) && model.Type == ModelType.Classifier)
		{
			return false;
		}

		if (!string.Equals(model.Provider, "github-copilot", StringComparison.Ordinal))
		{
			return true;
		}

		var ids = model.Type == ModelType.Classifier
			? credential.AvailableClassifierModelIds
			: credential.AvailableModelIds;
		if (ids is null)
		{
			return true;
		}

		foreach (var id in ids)
		{
			if (string.Equals(id, model.Id, StringComparison.Ordinal))
			{
				return true;
			}
		}

		return false;
	}
}
