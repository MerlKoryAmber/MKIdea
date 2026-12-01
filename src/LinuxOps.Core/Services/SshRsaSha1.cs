using System.Numerics;
using System.Security.Cryptography;
using Renci.SshNet;
using Renci.SshNet.Security;
using Renci.SshNet.Security.Cryptography;

namespace LinuxOps.Services;

/// <summary>
/// Вход ключом RSA на старые sshd, которые принимают только <c>ssh-rsa</c> (подпись SHA-1).
/// На EL9/EL10 системная политика запрещает OpenSSL подписи SHA-1 — SSH.NET падает с
/// «digital envelope routines::invalid digest». Здесь эта одна подпись (PKCS#1 v1.5, SHA-1)
/// считается без OpenSSL; rsa-sha2-256/512 и всё остальное — как было. На Windows не нужно (CNG).
/// </summary>
public static class SshRsaSha1
{
    public static IPrivateKeySource Fix(PrivateKeyFile file) =>
        OperatingSystem.IsWindows() || file.Key is not RsaKey ? file : new Source(file);

    private sealed class Source(PrivateKeyFile file) : IPrivateKeySource, IDisposable
    {
        public IReadOnlyCollection<HostAlgorithm> HostKeyAlgorithms { get; } = file.HostKeyAlgorithms
            .Select(a => a is KeyHostAlgorithm { Name: "ssh-rsa", Key: RsaKey rsa }
                ? new KeyHostAlgorithm("ssh-rsa", rsa, new Signature(rsa))
                : a)
            .ToList();

        public void Dispose() => file.Dispose();
    }

    /// <summary>RSASSA-PKCS1-v1_5 с SHA-1: CRT и ослепление (время подписи не зависит от закрытого ключа).</summary>
    public sealed class Signature(RsaKey key) : DigitalSignature
    {
        /// <summary>DigestInfo SHA-1 (RFC 8017, 9.2).</summary>
        private static readonly byte[] Sha1Info = Convert.FromHexString("3021300906052B0E03021A05000414");

        public override byte[] Sign(byte[] input)
        {
            var n = key.Modulus;
            var e = key.Exponent;
            var p = key.P;
            var q = key.Q;
            var k = Length(n);
            var m = new BigInteger(Encode(SHA1.HashData(input), k), isUnsigned: true, isBigEndian: true);

            BigInteger r, rInv;
            do r = Random(n); while (!TryInverse(r, n, out rInv));
            var blinded = m * BigInteger.ModPow(r, e, n) % n;

            var s1 = BigInteger.ModPow(blinded % p, key.D % (p - 1), p);
            var s2 = BigInteger.ModPow(blinded % q, key.D % (q - 1), q);
            var h = Mod(key.InverseQ * (s1 - s2), p);
            var s = (s2 + h * q) * rInv % n;

            // сбой в расчёте (битый ключ) — не отдавать серверу неверную подпись
            if (BigInteger.ModPow(s, e, n) != m)
                throw new CryptographicException("ssh-rsa: подпись не сошлась с ключом.");
            return Pad(s.ToByteArray(isUnsigned: true, isBigEndian: true), k);
        }

        public override bool Verify(byte[] input, byte[] signature)
        {
            var n = key.Modulus;
            var k = Length(n);
            if (signature.Length != k) return false;
            var s = new BigInteger(signature, isUnsigned: true, isBigEndian: true);
            if (s >= n) return false;
            var em = Pad(BigInteger.ModPow(s, key.Exponent, n).ToByteArray(isUnsigned: true, isBigEndian: true), k);
            return CryptographicOperations.FixedTimeEquals(em, Encode(SHA1.HashData(input), k));
        }

        private static byte[] Encode(byte[] hash, int k)
        {
            var tLen = Sha1Info.Length + hash.Length;
            if (k < tLen + 11) throw new CryptographicException("ssh-rsa: ключ слишком короткий.");
            var em = new byte[k];
            em[1] = 0x01;
            em.AsSpan(2, k - tLen - 3).Fill(0xFF);
            Sha1Info.CopyTo(em, k - tLen);
            hash.CopyTo(em, k - hash.Length);
            return em;
        }

        private static int Length(BigInteger n) => (int)((n.GetBitLength() + 7) / 8);

        private static byte[] Pad(byte[] v, int k)
        {
            if (v.Length == k) return v;
            var r = new byte[k];
            v.CopyTo(r, k - v.Length);
            return r;
        }

        private static BigInteger Mod(BigInteger a, BigInteger m)
        {
            var r = a % m;
            return r.Sign < 0 ? r + m : r;
        }

        private static BigInteger Random(BigInteger n)
        {
            var buf = new byte[Length(n) + 8];
            RandomNumberGenerator.Fill(buf);
            return new BigInteger(buf, isUnsigned: true) % (n - 3) + 2;
        }

        private static bool TryInverse(BigInteger a, BigInteger m, out BigInteger inv)
        {
            BigInteger t = 0, newT = 1, r = m, newR = a;
            while (!newR.IsZero)
            {
                var quot = r / newR;
                (t, newT) = (newT, t - quot * newT);
                (r, newR) = (newR, r - quot * newR);
            }
            inv = Mod(t, m);
            return r.IsOne;
        }
    }
}
