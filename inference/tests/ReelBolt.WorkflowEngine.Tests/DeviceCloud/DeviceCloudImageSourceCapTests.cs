#nullable enable
using System;
using System.Buffers.Binary;
using AwesomeAssertions;
using ReelBolt.Inference.Api.Services.DeviceCloud;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.DeviceCloud;

public class DeviceCloudImageSourceCapTests
{
    private static string PngOf(int totalBytes)
    {
        byte[] bytes = new byte[totalBytes];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16), 1);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), 1);
        return Convert.ToBase64String(bytes);
    }

    private static DeviceCloudOptions Capped(int bytes) => new() { MaxImageSourceBytes = bytes };

    [Fact]
    public void The_default_source_cap_is_the_largest_that_fits_the_signed_body_limit()
    {
        new DeviceCloudOptions().MaxImageSourceBytes.Should().Be(3_096_576);
    }

    [Fact]
    public void A_source_of_exactly_the_default_cap_is_accepted()
    {
        DeviceCloudOptions limits = new();

        DeviceCloudOutcome<DeviceCloudImageSource> decoded = DeviceCloudImages.DecodeSource(PngOf(limits.MaxImageSourceBytes), limits);

        decoded.Refusal.Should().BeNull();
        decoded.Value!.ContentType.Should().Be("image/png");
    }

    [Fact]
    public void A_source_one_byte_over_the_cap_is_refused_as_too_large()
    {
        DeviceCloudOutcome<DeviceCloudImageSource> decoded = DeviceCloudImages.DecodeSource(PngOf(1025), Capped(1024));

        decoded.Refusal!.Code.Should().Be("CLOUD_IMAGE_SOURCE_TOO_LARGE");
        decoded.Refusal.Status.Should().Be(400);
    }

    [Fact]
    public void A_source_exactly_at_the_cap_is_accepted()
    {
        DeviceCloudImages.DecodeSource(PngOf(1024), Capped(1024)).Refusal.Should().BeNull();
    }

    [Fact]
    public void A_gif_source_is_refused_as_invalid_whatever_it_claims()
    {
        string gif = Convert.ToBase64String("GIF89a\0\0\0\0"u8.ToArray());

        DeviceCloudImages.DecodeSource(gif, Capped(1024)).Refusal!.Code.Should().Be("CLOUD_IMAGE_SOURCE_INVALID");
    }
}
