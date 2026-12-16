#nullable enable
using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using ReelBolt.Inference.Api.Data;
using ReelBolt.Inference.Api.Services.DeviceCloud;
using ReelBolt.Inference.Api.Services.FolderSync;
using ReelBolt.Shared.Data.Models;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.DeviceCloud;

public class DeviceCloudImageSourceAuthPinTests
{
    private const string StartPath = "/api/v1/device/cloud/image/start";
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(0, null)]
    [InlineData(1, "CLOUD_IMAGE_SOURCE_TOO_LARGE")]
    public async Task A_worst_case_signed_image_start_at_and_one_byte_over_the_cap_passes_the_authenticator(int overCap, string? expectedCode)
    {
        // Given
        DeviceCloudOptions limits = new();
        byte[] source = new byte[limits.MaxImageSourceBytes + overCap];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(source, 0);
        BinaryPrimitives.WriteUInt32BigEndian(source.AsSpan(16), 1);
        BinaryPrimitives.WriteUInt32BigEndian(source.AsSpan(20), 1);
        string escapedPrompt = new string('<', limits.MaxImagePromptCharacters).Replace("<", "\\u003c");
        string json = "{\"mode\":\"edit\",\"prompt\":\"" + escapedPrompt +
                      "\",\"aspectRatio\":\"16:9\",\"sourceImage\":\"" + Convert.ToBase64String(source) +
                      "\",\"acceptCredits\":123456.789}";
        byte[] body = Encoding.UTF8.GetBytes(json);
        Signer signer = new();

        // When
        DeviceAuthResult auth = await signer.Send(body);

        // Then
        auth.Succeeded.Should().BeTrue($"a {body.Length}-byte body is within {DeviceRequestAuthenticator.MaxBodyBytes}");
        DeviceCloudOutcome<DeviceCloudImageSource> decoded = DeviceCloudImages.DecodeSource(Convert.ToBase64String(source), limits);
        decoded.Refusal?.Code.Should().Be(expectedCode);
    }

    private sealed class Signer
    {
        private readonly Ed25519PrivateKeyParameters _private;
        private readonly DeviceRequestAuthenticator _authenticator;
        private readonly Guid _deviceId = Guid.NewGuid();

        public Signer()
        {
            Ed25519KeyPairGenerator generator = new();
            generator.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
            AsymmetricCipherKeyPair pair = generator.GenerateKeyPair();
            _private = (Ed25519PrivateKeyParameters)pair.Private;
            InferenceApiDbContext db = new(new DbContextOptionsBuilder<InferenceApiDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            db.RunnerDevices.Add(new RunnerDevice
            {
                Id = _deviceId,
                Kind = RunnerKind.Desktop,
                Name = "Studio PC",
                OrganizationId = Guid.NewGuid(),
                PairedByUserId = Guid.NewGuid(),
                PublicKey = Convert.ToBase64String(((Ed25519PublicKeyParameters)pair.Public).GetEncoded()),
                CreatedAt = Now.UtcDateTime
            });
            db.SaveChanges();
            _authenticator = new DeviceRequestAuthenticator(db, new DeviceNonceCache(), NullLogger<DeviceRequestAuthenticator>.Instance, new FixedClock());
        }

        public Task<DeviceAuthResult> Send(byte[] body)
        {
            string timestamp = Now.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);
            string nonce = Base64Url(Guid.NewGuid().ToByteArray());
            Ed25519Signer signer = new();
            signer.Init(true, _private);
            byte[] signed = Encoding.UTF8.GetBytes(DeviceSignature.SignedString(_deviceId.ToString(), timestamp, nonce, "POST", StartPath, body));
            signer.BlockUpdate(signed, 0, signed.Length);
            DefaultHttpContext context = new();
            context.Request.Method = "POST";
            context.Request.Path = StartPath;
            context.Request.Body = new MemoryStream(body);
            context.Request.ContentLength = body.Length;
            context.Request.Headers[DeviceSignature.DeviceHeader] = _deviceId.ToString();
            context.Request.Headers[DeviceSignature.TimestampHeader] = timestamp;
            context.Request.Headers[DeviceSignature.NonceHeader] = nonce;
            context.Request.Headers[DeviceSignature.SignatureHeader] = Base64Url(signer.GenerateSignature());
            return _authenticator.AuthenticateAsync(context.Request, CancellationToken.None);
        }

        private static string Base64Url(byte[] value) =>
            Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
