#nullable enable
using System;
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
using ReelBolt.Inference.Api.Services.FolderSync;
using ReelBolt.Shared.Data.Models;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.FolderSync;

/// <summary>
/// ML-DSA-65 beside Ed25519 on device requests. A device that registered an ML-DSA key must present a
/// verifying ML-DSA signature (no downgrade to Ed25519 alone); a device without one stays Ed25519-only.
/// The known-answer vector was produced by the Go runner (runner/internal/deviceapi/mldsa_test.go).
/// </summary>
public class DeviceMlDsaAuthTests
{
    private const string GoldenSigned = "reelbolt-device-request-v1|3f2504e0-4f89-41d3-9a0c-0305e82c3301|2026-10-11T09:41:00Z|oKGio6SlpqeoqaqrrK2urw|POST|/api/v1/device/folder-links|7b0a0217a798ac5c6175fcea2de5771c0a76fd8e7df6ac53a433f48231a91617";
    private const string GoldenPublicKey = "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";
    private const string GoldenSignature = "0y2wnLltxfIA25iI8n5FkmLWNEZfWQbCfUcBo8i-RSXzaxI9-4dmllQGw0fF9iGyA-ltQorhoaR3MJeBDNLoyoErmGLM0gm6U980hXzjcDBZUuJA7NKpTVEoy3VnoL94ckmqXoKftSWs-wbzK6tQwBhXQJNirqyZxtF3ftQKSbAh2-zjubcOirO-4oOCkIJV69VUqrhi8Yv5au8Lh5hsM5MJOdSBcGaIib2lQQo5aBFynkyQ-V3JT9z2y9jvMNJVh8DDu8HI2RRJVL2QI4oBX9SyyJ92yY3racs2fjhoebkVFGfmUU9Xl1BSUnIcWiLzQQwByei2YPa0Py10ubD391cciK5-6ZzT-dpgDv831SIr6j7QkEbnPNKZcceolYwbk4OmAjArvX4ACg6aNgR8DbB-VUCKxGfEwh_XjgmkywBSP8BrdQHFL9rlqtYOfoMhzOeKvVh9IkZw3HQLFr6QZL0B-f-ay0JaKQSYWHxovWOFP620mdwqrh3af47aB4ehaLmJ9DaCGvN6XpxXRL6C6q97BcVd5YR3sFGJZ3NWhpIbtE9jJftZzjsU4FmBOheX5PhoIlwky783kA1UXqiw3h0JGSBxtSYp1eDAn_SPwOJ4lb4zjh2M21rToTEj4Hr4s2S6g-p8U8tHZbXCZqrVioaVwtiSiXT3RTnrFW5-ufgpmo0LRqp12bk_KmippstDNsyHuQcW4LdQlzLO-6sjGDNYUW0PL5fddUMuU_CzHHM0tTWg219r_ghZG19ZnKz05lsxOGZaFVJgdvcZ-JlCfO3EczMSQTzYmE75JWn6a7jwk9sNC45um22mPwmtIO6yVPWpMc-AIazyWqtGCUXRW6Io5U_-Iv7qUYRIOAIe_DZCdEWYclas0DeA5vdRzDjQ9mVPga4Rtg5SYqLtza91lbO1YYfG4i5rYOpcD5Nfbzi0w9dhgTB29eEOguup8Zuo-ARmvV-yPigFNWb2emFZRtlejZTPV5tdj6LDCslrSY_En7TdBfTsdqSfrbTj3a1I-5vwEjRCubwSpe3FiWuphpmPtU1bYXnqi1j_TIx7Xo1YHD0fIsEGCgvCd_foXm8vHjYhN0oCOnQWOYBLUP4u8gdsKZ8CuLoaggXIsytNhlrqSqabkEPwnKimakzwe8iUGJ1sE04-0_ffrIbMFtPJrb_woWxEec6kg-ha3aIQawFho-0pMG95QDZPpk7Z25_-fsYg6FtewFby1lfI6ACVw67RP9H2mY0nK0HrV6_lxLTKcefaCwnSUyRwAI1a7dwgrrGdmF0Ckw2A0A9S29PXju5NzquzY2U3LQn75eKm-vz6sp-ZLh0XMoP_FA_tmvGeQwI2x6X_wq7r9DfMe3A0g99TUVA_Ctz9i_qnrb2rVaKhZqqaSkj1YhX_W_06SZBDwk0I2rEM03QLeaEOoxhnDz6ReDcx1bAZ1MtnPEaGLjOZKokQI_-AuRsQ72nAyklrzWqTogvU6TXSr-z6xIQoKReRo1p03AKa2MqzRGwFrwiSIo3FcMmVJ4GRggKcZGd5g4Oph1AGY5D-biRZVQPAaYTx7iTi-wloz-rqnu2u1m-J5ZPvkPSQY8iyrw4C1RmuiLcy5xxjKoR0D9nTr0JHAlQxvEZHoMEF1RnqbeSN8NiZ9aziYhnJUUBX_AJEMzoZLmNsISLPlUqP8xmVnbsbAbfqRCDzPYl2viPV2qJuIGpeCHvge_xcjWNoHwKiDtHV-zYgyaSOdyhDYWu1oYiYStQX9PMzJs2FB6N20_pB8wkzW69rwmSShp3TgM8pJSPccUwQvLzqG7QENJ_EziEWOd8M9tQLa9AfYfPF88f9iwb5aiPkzAp4upiaWtt7VvDI3SjTXkoqqHPBs7-XktGKL4ipZ6KzUj2VXf9j6bqH0SB9qLc3ULgGS1P15PAxzSz9C46Rmu8UudIrlHFOAlm0QsqiiWo5HmPJ_6b9Dmni6G7yF_EhEEY6vA18GvYT2ACcMeb8xeLjT29Vkw-cpIo9tyYjylgF6vUst0hfJ5HihCZIRXU-0j2cspQ8TNe4j7ltYQAQ5dBYGBfVOth43gCv_zmgv1zK_lZu3-e9SiCX-a6aH0rWQU7eh3hYBD6p3iHsFRofCUAtY1ukHMNHtzTkqBH0KcKDJbjx6T7vClfcjdm6cBdyLpwj4TR9fK0fYfrVd9JFqjFeiNcB7eWzUeBlIdMxL477gX79SX0ok7S0y3HiRa3QSKmgEgR5ohVsp6UtNoz4hGXMFllBM8js8QHYiIskvow2SKmP8OXeF4-WJEYVxzJ9oFkLu74YtOyrCBFtxVH6tluiTILdNRcasu_OCeyEElsVmM4eAqPsJkCAeFHHJdY-n0cx9Oeb82Vy5JD1770-EuuULKTX_3SJ17n2i7jUCSxnHaLQhdfU-nvBQBp-xHkXe6EdZBNlPv3IKdJ9NHOcjFpGmHBjSdbSEbG9Sc_d81eNOutXuHqToc082NprrIn7-Gi7J936E7XN5NpuTFX5wsmNh1Jr6ZgstuQLa8mBNGsS6P3W3i1v_DDUMErNOKE3_VSvfy8wunopu_i1WlEpbk2UvJs7ypiULBtfIFwViyI6xlGTorKtRuAJLIN7mOC2GoatRpcomO2_OWGCagCay-KQqH9bcBxeIcTsTOVtZGq9tVL9UzhtH9S7qGZL4i4Q0YRGtc_46QX8opu2KdARwovq60jn9lR0LuO6XvHpeApzJltNCoQXJmfU1di86M5oLmeCx9kCrLdEGA0dC9L-Trc__D-V-rtBb1l6tSd1yDY1YQ5Dx8SsRwF3E4HDeFIoPCvSJOXgeM-jqsh23ZHq9wU_Owt-TpqMBw1t6UeJmjKwulKvTHwD9OibAvOWEaVB-3xWKOy5uPcLlVrPQLU7vulMgwnCqhYkd8pcb3Pnq53lvwIWxOic5ousyWdba3fMFtFNNR5HJaMc8LVenKx4J58z8spUcazMWe6MLSaIKXWhTuQH0CrcAtIXLiHJcXspL_Mb3X7OROSzYAR7grikfaeyCLDcdicpZeoRUrFlARiNa44oK9sYlZr-NlOVTIKtLWRFrGJFyfgCO7iUBcuQRIGgDk3h5Ycv76JasKcvqQ8FSHWLzAcdtUOQZLhmGKU9ven0ueSAdC2w_X38c9_23cWDw-Ye_rdnkVlv5__oTSNhshRNkFNU8D7EX5sEUheiyGm5h3HVb44zhibuOC3iKCuASwEs8Ucg9LDCdAo0InWjofE-SVv09l7zBV-ajUwk7tE7vBGoQWKq2OkfdkoInEXDa0Pirsxf5GZa5DvhzKqKRP-3F-Vj08xhSbxFZhox0guzyaOFTVRXTlLyQMaam7sUBNsQ_u1234DvPaSHcK2ey551A69-o1uL4HSKuoTPFOptkLTwkRa0u9YBcOM9Nzh9pOC9-q0A8K2mC4BVD-a8ck73XByEx5ZkJwwM8wj8HbD5fUdfSKo-NRZ_Z5Hgd-g11DcSDhxDlQ0-KJTwT8j1091hfBMDV2mLCOx2AcKli_I_7JWUAW_lAPnAUcg1Lr_COtwvjgviGVkqC_5HXqpxpEmHAAzqTfdy5dAI3cG-uq8pdE4MBk8prI2cqPeXJz0RNJvmei7HIs5ml-qqcY4zdzHWPnRLyWgZgJz6kAW9CnuRTqpcxwsMiD6ARp-AG42i0QClpCQXJH_0I_gjgxslxEezDdahfBBDvALyia91HlPKA4jIQtW1Vo__oZVOalcbsaFhgbIzzsGJNBoCMwFOwmKHkjxaJG-F7bYw4wSHEltlk7_BTH9XnK8knuBe_BaXbV9CJAREOGvDVRmbyfGlx6YVuNBQopsaurbj1lENDQ7mf6P-khZVXk2FJVfUne3gJKQgO6z2k7gKuLWASVkV9y1CNzhAXqEdcNvGmPxN_7m2cDXWFCjZCpr2_vqKGRD6Gn1NC61k_dSWlLoa03JvtmyqeoHQ30Y2bXlOGzPOhZKFeamjyI11eCLPlHikbcsu__-bN295JAWBcw3wigbuZ5YFNep-pfh9cN5aR1UXHd7cXV3rgUhaxdGa0IN5NsvvNTCKfIRhGjdJufg7YflTkeNXu5o1rrHbwPK2_O6oHXAU51AlM4CvCu3uMLMzk6BaG3WnHZrkzHjzNEISKcYaqMb662zHpEoGbGydwV-THpR6JB8otZhUGn76QT2oH3GaSOP5839P5F1NDZT3QzzUjYt_L4Rq78K_SYtOiL60wmK3GC_ChI2EGZ0vTGitexSbNknoYDQZfvqP5swadSFWyqlPYS2Ij2XT44Byu4To1k0u1AFLsG8ZZVG_s4xfAx3R8Cra01Gn50qhO3Fp3SiwYT9ZO6TbUqZGh4wqi5PS6_YCbHChCxIgba3CxyEpPF5kwvf-IDZkjqCpyd33UszlAAAAAAAAAAAAAAAAAAAAAAAABgoRGSIl";

    private static readonly DateTimeOffset Now = new(2026, 10, 11, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_signature_made_by_the_Go_runner_verifies()
    {
        DeviceSignature.VerifyMlDsa(GoldenPublicKey, GoldenSigned, GoldenSignature).Should().BeTrue();
    }

    [Fact]
    public void A_tampered_message_or_signature_does_not_verify()
    {
        DeviceSignature.VerifyMlDsa(GoldenPublicKey, GoldenSigned + "x", GoldenSignature).Should().BeFalse();

        char first = GoldenSignature[40] == 'A' ? 'B' : 'A';
        string tampered = GoldenSignature[..40] + first + GoldenSignature[41..];
        DeviceSignature.VerifyMlDsa(GoldenPublicKey, GoldenSigned, tampered).Should().BeFalse();
        DeviceSignature.VerifyMlDsa(GoldenPublicKey, GoldenSigned, "not-a-signature").Should().BeFalse();
        DeviceSignature.VerifyMlDsa("AAAA", GoldenSigned, GoldenSignature).Should().BeFalse();
    }

    [Fact]
    public async Task An_Ed25519_only_device_authenticates_without_the_ML_DSA_headers()
    {
        Fixture f = new(withMlDsa: false);
        (await f.Send(mlDsa: false, alg: null)).Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task A_dual_signed_request_from_a_device_with_an_ML_DSA_key_authenticates()
    {
        Fixture f = new(withMlDsa: true);
        (await f.Send(mlDsa: true, alg: DeviceSignature.AlgMlDsa65)).Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task A_device_with_an_ML_DSA_key_is_refused_when_the_ML_DSA_signature_is_missing()
    {
        Fixture f = new(withMlDsa: true);
        DeviceAuthResult result = await f.Send(mlDsa: false, alg: null);
        result.Failure.Should().Be(DeviceAuthFailure.MissingPostQuantumSignature);
    }

    [Fact]
    public async Task A_wrong_algorithm_identifier_is_refused()
    {
        Fixture f = new(withMlDsa: true);
        DeviceAuthResult result = await f.Send(mlDsa: true, alg: "ml-dsa-44");
        result.Failure.Should().Be(DeviceAuthFailure.BadSignatureAlgorithm);
    }

    [Fact]
    public async Task A_bad_ML_DSA_signature_is_refused_and_not_skipped()
    {
        Fixture f = new(withMlDsa: true);
        DeviceAuthResult result = await f.Send(mlDsa: true, alg: DeviceSignature.AlgMlDsa65, tamperMlDsa: true);
        result.Failure.Should().Be(DeviceAuthFailure.BadPostQuantumSignature);
    }

    private sealed class Fixture
    {
        private readonly InferenceApiDbContext _db;
        private readonly DeviceRequestAuthenticator _authenticator;
        private readonly Ed25519PrivateKeyParameters _ed;
        private readonly MLDsaPrivateKeyParameters _pq;
        private readonly Guid _deviceId = Guid.NewGuid();

        public Fixture(bool withMlDsa)
        {
            SecureRandom random = new();
            _ed = new Ed25519PrivateKeyParameters(random);
            MLDsaKeyPairGenerator pqGenerator = new();
            pqGenerator.Init(new MLDsaKeyGenerationParameters(random, MLDsaParameters.ml_dsa_65));
            var pair = pqGenerator.GenerateKeyPair();
            _pq = (MLDsaPrivateKeyParameters)pair.Private;

            _db = new InferenceApiDbContext(
                new DbContextOptionsBuilder<InferenceApiDbContext>()
                    .UseInMemoryDatabase(Guid.NewGuid().ToString())
                    .Options);
            _db.RunnerDevices.Add(new RunnerDevice
            {
                Id = _deviceId,
                Kind = RunnerKind.Desktop,
                Name = "Studio PC",
                OrganizationId = Guid.NewGuid(),
                PairedByUserId = Guid.NewGuid(),
                PublicKey = Convert.ToBase64String(_ed.GeneratePublicKey().GetEncoded()),
                PublicKeyMlDsa = withMlDsa ? Convert.ToBase64String(((MLDsaPublicKeyParameters)pair.Public).GetEncoded()) : null,
                CreatedAt = Now.UtcDateTime
            });
            _db.SaveChanges();
            _authenticator = new DeviceRequestAuthenticator(
                _db, new DeviceNonceCache(), NullLogger<DeviceRequestAuthenticator>.Instance, new FixedClock(Now));
        }

        public async Task<DeviceAuthResult> Send(bool mlDsa, string? alg, bool tamperMlDsa = false)
        {
            const string path = "/api/v1/device/folder-links";
            string timestamp = Now.ToString("yyyy-MM-ddTHH:mm:ssZ");
            string nonce = Base64Url(Encoding.UTF8.GetBytes(Guid.NewGuid().ToString("N")));
            string signed = DeviceSignature.SignedString(_deviceId.ToString(), timestamp, nonce, "POST", path, []);
            byte[] message = Encoding.UTF8.GetBytes(signed);

            Ed25519Signer edSigner = new();
            edSigner.Init(true, _ed);
            edSigner.BlockUpdate(message, 0, message.Length);

            DefaultHttpContext context = new();
            context.Request.Method = "POST";
            context.Request.Path = path;
            context.Request.Body = new MemoryStream();
            context.Request.Headers[DeviceSignature.DeviceHeader] = _deviceId.ToString();
            context.Request.Headers[DeviceSignature.TimestampHeader] = timestamp;
            context.Request.Headers[DeviceSignature.NonceHeader] = nonce;
            context.Request.Headers[DeviceSignature.SignatureHeader] = Base64Url(edSigner.GenerateSignature());
            if (alg is not null) context.Request.Headers[DeviceSignature.SignatureAlgHeader] = alg;
            if (mlDsa)
            {
                MLDsaSigner pqSigner = new(MLDsaParameters.ml_dsa_65, false);
                pqSigner.Init(true, new ParametersWithContext(_pq, Encoding.UTF8.GetBytes(DeviceSignature.MlDsaContext)));
                pqSigner.BlockUpdate(message, 0, message.Length);
                byte[] signature = pqSigner.GenerateSignature();
                if (tamperMlDsa) signature[10] ^= 0x01;
                context.Request.Headers[DeviceSignature.SignatureMlDsaHeader] = Base64Url(signature);
            }

            return await _authenticator.AuthenticateAsync(context.Request, CancellationToken.None);
        }

        private static string Base64Url(byte[] bytes) =>
            Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
