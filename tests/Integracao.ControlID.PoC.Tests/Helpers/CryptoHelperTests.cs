using Integracao.ControlID.PoC.Helpers;

namespace Integracao.ControlID.PoC.Tests.Helpers;

public class CryptoHelperTests
{
    [Fact]
    public void VerifyPassword_AcceptsPbkdf2Hash()
    {
        var hash = CryptoHelper.HashPassword("senha-segura");

        Assert.True(CryptoHelper.IsPbkdf2Hash(hash));
        Assert.True(CryptoHelper.VerifyPassword("senha-segura", hash));
        Assert.False(CryptoHelper.VerifyPassword("senha-incorreta", hash));
    }

    [Fact]
    public void VerifyPassword_RejectsIncompleteAndMalformedRecords()
    {
        var input = Guid.NewGuid().ToString("N");
        var parts = CryptoHelper.HashPassword(input).Split('$');
        Assert.Equal(16, Convert.FromBase64String(parts[2]).Length);
        Assert.Equal(32, Convert.FromBase64String(parts[3]).Length);
        Assert.False(CryptoHelper.VerifyPassword(input, " "));
        Assert.False(CryptoHelper.VerifyPassword(input, string.Join('$', parts[..3])));
        foreach (var (index, replacement) in new[]
        {
            (1, "invalid"), (1, "0"), (2, "!"), (2, ""), (3, "!"), (3, ""),
            (2, Convert.ToBase64String(new byte[15])), (2, Convert.ToBase64String(new byte[17])),
            (3, Convert.ToBase64String(new byte[31])), (3, Convert.ToBase64String(new byte[33])),
            (3, Convert.ToBase64String(Convert.FromBase64String(parts[3])[..16]))
        })
        {
            var damaged = parts.ToArray();
            damaged[index] = replacement;
            Assert.False(CryptoHelper.VerifyPassword(input, string.Join('$', damaged)));
        }
    }

    [Fact]
    public void Random_material_has_the_requested_byte_length()
    {
        Assert.Equal(32, Convert.FromBase64String(CryptoHelper.GenerateSecureToken()).Length);
        Assert.Equal(16, Convert.FromBase64String(CryptoHelper.GenerateSalt()).Length);
        Assert.Equal(48, Convert.FromBase64String(CryptoHelper.GenerateSecureToken(48)).Length);
        Assert.Equal(24, Convert.FromBase64String(CryptoHelper.GenerateSalt(24)).Length);
    }

    [Fact]
    public void VerifyPassword_AcceptsLegacySha256Hash()
    {
        var salt = CryptoHelper.GenerateSalt();
        var legacyHash = CryptoHelper.ComputeSha256Hash("senha-legada", salt);

        Assert.True(CryptoHelper.VerifyPassword("senha-legada", legacyHash, salt));
    }
}
