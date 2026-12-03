using System.Security.Cryptography;
using System.Text;
using GlDrive.Services;
using Xunit;

namespace GlDrive.Tests;

/// <summary>
/// One compiled-in key meant a lost or exposed key could only be replaced by reinstalling every
/// machine by hand. The verifier accepts any key in a short list so the next key can be shipped,
/// signed by the current one, before it is needed.
/// </summary>
public sealed class UpdateSignatureKeyListTests
{
    private const string Checksums = "aa11 *GlDrive-v9.9.9-win-x64.zip\n";

    private static (string PublicPem, string Signature) Sign(string text, bool withBom = false)
    {
        using var rsa = RSA.Create(2048);
        var data = Encoding.UTF8.GetBytes(text);
        if (withBom) data = [0xEF, 0xBB, 0xBF, .. data];
        var signature = rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return (rsa.ExportSubjectPublicKeyInfoPem(), Convert.ToBase64String(signature));
    }

    [Fact]
    public void A_signature_from_an_unlisted_key_is_rejected()
    {
        var (_, signature) = Sign(Checksums);
        var (otherKey, _) = Sign(Checksums);

        Assert.False(UpdateChecksumSignature.Verify(Checksums, signature));
        Assert.False(UpdateChecksumSignature.Verify(Checksums, signature, [otherKey]));
        Assert.False(UpdateChecksumSignature.Verify(Checksums, signature, []));
    }

    [Fact]
    public void A_signature_from_any_listed_key_is_accepted()
    {
        var (currentKey, currentSignature) = Sign(Checksums);
        var (nextKey, nextSignature) = Sign(Checksums);

        Assert.True(UpdateChecksumSignature.Verify(Checksums, currentSignature, [currentKey, nextKey]));
        Assert.True(UpdateChecksumSignature.Verify(Checksums, nextSignature, [currentKey, nextKey]));
        Assert.False(UpdateChecksumSignature.Verify(Checksums + "tampered", nextSignature, [currentKey, nextKey]));
    }

    [Fact]
    public void A_signature_over_the_BOM_prefixed_bytes_still_verifies()
    {
        var (key, signature) = Sign(Checksums, withBom: true);
        Assert.True(UpdateChecksumSignature.Verify(Checksums, signature, [key]));
    }

    [Fact]
    public void Malformed_signature_text_is_rejected_not_thrown()
    {
        var (key, _) = Sign(Checksums);
        Assert.False(UpdateChecksumSignature.Verify(Checksums, "not base64 !!", [key]));
        Assert.False(UpdateChecksumSignature.Verify(Checksums, "", [key]));
    }

    [Fact]
    public void The_embedded_key_is_the_single_trusted_key_and_verifies_a_published_release()
    {
        Assert.Single(UpdateChecksumSignature.TrustedPublicKeysPem);

        // checksums.sha256 and checksums.sha256.sig exactly as published for v3.20.40.
        var checksums = Encoding.UTF8.GetString(Convert.FromBase64String(
            "NjEwZTYxODdmYzE3MmY3YWY1ZmRmMmQxNmI3YjUyOWNiNzBjN2RhMThhNDU0NGNlN2JjNjM3MmIxNWMwNjI5NSAqR2xEcml2ZVNldHVw" +
            "LXYzLjIwLjQwLmV4ZQo1NDg5NmUzOTk4NGQ0ODBjMzk1Njk0M2YyYWU0OTBlZjY0ODQwY2U5NjEwYjJhMDE1NzA3NTEyY2JhZWJmMTM5" +
            "ICpHbERyaXZlLXYzLjIwLjQwLXdpbi14NjQuemlwCg=="));
        const string signature =
            "Ch3B7Kp04QkkJVMU9VCBBHECWO38WoRjBFA8jLPTpn2A+dYuX/AI3+AlD/QnC79TgXz4Jh9RHk1sLnFCvK3XC3/OgCVM0WD2qTrlxIhk" +
            "rlr1Y0hj/AaVsz32e1jxA8B4BZwBB1waXKkPTgd1Tajv0gv5MNyxwWOowV7S8CIeLNVNe8P7eDvh4YKRcDha/dTMugvU7oI+ii6nssX9" +
            "2GaUNebCsNyDNxB0q89IE+OIJZHr+7fMm7BBUNvxrCt5qgqfDfU3OQodfa5e2qnR8P7eOJonCsy9MbyNYV7Glx/WuxV38ecMKFlBlp6q" +
            "w1+/76UgofSxaoA/qv44pRNlpKGWYw==";

        Assert.Contains("GlDrive-v3.20.40-win-x64.zip", checksums);
        Assert.True(UpdateChecksumSignature.Verify(checksums, signature));
        Assert.False(UpdateChecksumSignature.Verify(checksums.Replace("54896e", "54896f"), signature));
    }
}
