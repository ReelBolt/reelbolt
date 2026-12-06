using System;
using System.Diagnostics;
using System.Linq;
using AwesomeAssertions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests;

public class IdentityModelVersionAlignmentTests
{
    [Fact]
    public void Every_IdentityModel_package_resolves_to_one_version()
    {
        Type[] anchors =
        [
            typeof(SecurityToken),
            typeof(JsonWebToken),
            typeof(ConfigurationManager<>),
            typeof(OpenIdConnectConfiguration),
            typeof(System.IdentityModel.Tokens.Jwt.JwtSecurityToken)
        ];

        string[] versions = anchors
            .Select(t => FileVersionInfo.GetVersionInfo(t.Assembly.Location))
            .Select(v => $"{v.FileMajorPart}.{v.FileMinorPart}.{v.FileBuildPart}")
            .Distinct()
            .ToArray();

        versions.Should().HaveCount(1, "the JwtBearer packages must not pull an older IdentityModel set beside the pinned one: {0}", string.Join(", ", versions));
    }
}
