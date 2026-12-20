using System.Security.Cryptography;
using System.Text;

namespace EveDealer.Core.Auth;

public static class TokenProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("EveDealer.Core.Token.v1");

    public static string Protect(string plainText)
    {
        if (string.IsNullOrEmpty(plainText)) return "";
        var cipher = ProtectedData.Protect(Encoding.UTF8.GetBytes(plainText), Entropy, DataProtectionScope.CurrentUser);
        return "dpapi:" + Convert.ToBase64String(cipher);
    }

    public static string Unprotect(string protectedText)
    {
        if (string.IsNullOrEmpty(protectedText)) return "";
        if (!protectedText.StartsWith("dpapi:", StringComparison.Ordinal))
            throw new CryptographicException("不支持的令牌加密格式");
        var plain = ProtectedData.Unprotect(Convert.FromBase64String(protectedText["dpapi:".Length..]), Entropy, DataProtectionScope.CurrentUser);
        return Encoding.UTF8.GetString(plain);
    }
}
