using System.Runtime.InteropServices;
using AwesomeAssertions;
using ReelBolt.Engine.Host.Rpc;
using Xunit;

namespace ReelBolt.Engine.Host.Tests.Rpc;

public sealed class WindowsArchitectureTests
{
    [Theory]
    [InlineData(Architecture.X64, Architecture.X64, true)]
    [InlineData(Architecture.Arm64, Architecture.Arm64, false)]
    [InlineData(Architecture.Arm64, Architecture.X64, false)]
    [InlineData(Architecture.X64, Architecture.X86, false)]
    [InlineData(Architecture.X86, Architecture.X86, false)]
    public void Windows_is_supported_only_for_an_x64_process_on_an_x64_system(Architecture operatingSystem, Architecture process, bool supported)
    {
        ScratchRootClaim.SupportsWindows(operatingSystem, process).Should().Be(supported);
    }
}
