using Whatsapp;

namespace WhatsApp.Protocol.Noise;

public sealed record VerifiedServerCertChain(
    byte[] IntermediateKey,
    ulong IntermediateNotBefore,
    ulong IntermediateNotAfter,
    byte[] LeafKey,
    ulong LeafNotBefore,
    ulong LeafNotAfter);

/// <summary>
/// Verifies WhatsApp Noise server certificate chains against WhatsApp's pinned root key using XEdDSA.
/// Mirrors <c>wacore-noise</c> <c>NoiseHandshake::verify_server_cert</c>.
/// </summary>
public static class NoiseCertVerifier
{
    public const uint RootIssuerSerial = 0;

    /// <summary>
    /// WhatsApp pinned Curve25519 root public key for Noise server certificate verification.
    /// </summary>
    public static ReadOnlySpan<byte> RootPublicKey =>
    [
        0x14, 0x23, 0x75, 0x57, 0x4d, 0x0a, 0x58, 0x71, 0x66, 0xaa, 0xe7, 0x1e, 0xbe, 0x51, 0x64, 0x37,
        0xc4, 0xa2, 0x8b, 0x73, 0xe3, 0x69, 0x5c, 0x6c, 0xe1, 0xf7, 0xf9, 0x54, 0x5d, 0xa8, 0xee, 0x6b
    ];

    public static VerifiedServerCertChain VerifyServerCert(ReadOnlySpan<byte> certChainBytes, ReadOnlySpan<byte> serverStaticPublicKey) =>
        VerifyServerCertWithRoot(certChainBytes, serverStaticPublicKey, RootPublicKey);

    internal static VerifiedServerCertChain VerifyServerCertWithRoot(
        ReadOnlySpan<byte> certChainBytes,
        ReadOnlySpan<byte> serverStaticPublicKey,
        ReadOnlySpan<byte> rootPublicKey)
    {
        if (rootPublicKey.Length != 32)
        {
            throw new ArgumentException("Root public key must be 32 bytes.", nameof(rootPublicKey));
        }
        if (serverStaticPublicKey.Length != 32)
        {
            throw new ArgumentException("Server static key must be 32 bytes.", nameof(serverStaticPublicKey));
        }

        CertChain chain = CertChain.Parser.ParseFrom(certChainBytes);
        var intermediate = chain.Intermediate ?? throw new InvalidDataException("Missing intermediate Noise certificate.");
        var leaf = chain.Leaf ?? throw new InvalidDataException("Missing leaf Noise certificate.");

        var (intermediateDetails, intermediateDetailsBytes, intermediateKey, intermediateSignature) =
            ParseCertificate(intermediate, "Intermediate");

        if (intermediateDetails.IssuerSerial != RootIssuerSerial)
        {
            throw new InvalidDataException(
                $"Unexpected intermediate certificate issuer serial {intermediateDetails.IssuerSerial}, expected {RootIssuerSerial}.");
        }

        if (!XEdDSA.Verify(rootPublicKey.ToArray(), intermediateDetailsBytes, intermediateSignature))
        {
            throw new InvalidDataException("Intermediate Noise certificate failed XEdDSA verification against root key.");
        }

        var (leafDetails, leafDetailsBytes, leafKey, leafSignature) =
            ParseCertificate(leaf, "Leaf");

        if (leafDetails.IssuerSerial != intermediateDetails.Serial)
        {
            throw new InvalidDataException(
                $"Leaf issuer serial {leafDetails.IssuerSerial} does not match intermediate serial {intermediateDetails.Serial}.");
        }

        if (!XEdDSA.Verify(intermediateKey, leafDetailsBytes, leafSignature))
        {
            throw new InvalidDataException("Leaf Noise certificate failed XEdDSA verification against intermediate key.");
        }

        if (!leafKey.AsSpan().SequenceEqual(serverStaticPublicKey))
        {
            throw new InvalidDataException("Leaf certificate key does not match decrypted server static key.");
        }

        return new VerifiedServerCertChain(
            intermediateKey,
            intermediateDetails.NotBefore,
            intermediateDetails.NotAfter,
            leafKey,
            leafDetails.NotBefore,
            leafDetails.NotAfter);
    }

    private static (CertChain.Types.NoiseCertificate.Types.Details Details, byte[] DetailsBytes, byte[] Key, byte[] Signature) ParseCertificate(
        CertChain.Types.NoiseCertificate certificate,
        string role)
    {
        if (!certificate.HasDetails || !certificate.HasSignature)
        {
            throw new InvalidDataException($"{role} certificate is missing details or signature.");
        }

        byte[] signature = certificate.Signature.ToByteArray();
        if (signature.Length != 64)
        {
            throw new InvalidDataException($"{role} certificate signature length {signature.Length} != 64.");
        }

        byte[] detailsBytes = certificate.Details.ToByteArray();
        var details = CertChain.Types.NoiseCertificate.Types.Details.Parser.ParseFrom(detailsBytes);

        if (!details.HasIssuerSerial)
        {
            throw new InvalidDataException($"{role} certificate is missing issuer_serial.");
        }
        if (!details.HasSerial)
        {
            throw new InvalidDataException($"{role} certificate is missing serial.");
        }
        if (!details.HasKey)
        {
            throw new InvalidDataException($"{role} certificate is missing key.");
        }

        byte[] key = details.Key.ToByteArray();
        if (key.Length != 32)
        {
            throw new InvalidDataException($"{role} certificate key length {key.Length} != 32.");
        }

        return (details, detailsBytes, key, signature);
    }
}
