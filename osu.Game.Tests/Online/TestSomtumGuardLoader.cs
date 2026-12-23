// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Security.Cryptography;
using NUnit.Framework;
using osu.Game.Online;

namespace osu.Game.Tests.Online
{
    [TestFixture]
    public class TestSomtumGuardLoader
    {
        [Test]
        public void TestPinnedPublicKeysAreStrictlyScopedByHost()
        {
            Assert.Multiple(() =>
            {
                Assert.That(SomtumGuardLoader.PinnedPublicKeyForUrl("https://osu.somtum.fun"), Is.EqualTo(SomtumGuardLoader.PROD_SPKI_BASE64));
                Assert.That(SomtumGuardLoader.PinnedPublicKeyForUrl("https://osu.blueskychan.dev"), Is.EqualTo(SomtumGuardLoader.DEV_SPKI_BASE64));
                Assert.That(SomtumGuardLoader.PinnedPublicKeyForUrl("https://osu.freedomdive.dev"), Is.EqualTo(SomtumGuardLoader.DEV_SPKI_BASE64));

                Assert.That(SomtumGuardLoader.PinnedPublicKeyForUrl("https://morasooma.net"), Is.Null);
                Assert.That(SomtumGuardLoader.PinnedPublicKeyForUrl("https://lazer-api.g0v0.top"), Is.Null);
                Assert.That(SomtumGuardLoader.PinnedPublicKeyForUrl("https://evil-somtum.fun.example.com"), Is.Null);
            });
        }

        [Test]
        public void TestSignatureVerificationRejectsTamperedOrWrongKeyPayload()
        {
            byte[] fakePe = new byte[8192];
            fakePe[0] = (byte)'M';
            fakePe[1] = (byte)'Z';
            RandomNumberGenerator.Fill(fakePe.AsSpan(2));
            string sha = Convert.ToHexString(SHA256.HashData(fakePe)).ToLowerInvariant();

            // A random key must never verify against either pinned Somtum key.
            using var rogue = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            string rogueSig = Convert.ToBase64String(
                rogue.SignData(fakePe, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

            Assert.Multiple(() =>
            {
                Assert.That(SomtumGuardLoader.VerifySignedModule("https://osu.somtum.fun", fakePe, sha, rogueSig), Is.False);
                Assert.That(SomtumGuardLoader.VerifySignedModule("https://osu.blueskychan.dev", fakePe, sha, rogueSig), Is.False);
                Assert.That(SomtumGuardLoader.VerifySignedModule("https://morasooma.net", fakePe, sha, rogueSig), Is.False);
                Assert.That(SomtumGuardLoader.VerifySignedModule("https://osu.somtum.fun", new byte[100], sha, rogueSig), Is.False);
            });
        }
    }
}
