using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using Xunit;

namespace ReelBolt.WorkflowEngine.Tests.TestSupport;

public sealed class LoopbackHttpListenerTests
{
    [Fact]
    public void Start_moves_on_to_the_next_port_when_the_first_is_held()
    {
        using HttpListener holder = new();
        TcpListener probe = new(IPAddress.Loopback, 0);
        probe.Start();
        int held = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        holder.Prefixes.Add($"http://127.0.0.1:{held}/");
        holder.Start();
        TcpListener other = new(IPAddress.Loopback, 0);
        other.Start();
        int free = ((IPEndPoint)other.LocalEndpoint).Port;
        other.Stop();
        Queue<int> ports = new([held, held, free]);

        LoopbackHttpListener bound = LoopbackHttpListener.Start(ports.Dequeue, 5);

        bound.Port.Should().Be(free);
        bound.Listener.IsListening.Should().BeTrue();
        bound.Dispose();
    }

    [Fact]
    public void Dispose_releases_the_port_and_can_be_repeated()
    {
        LoopbackHttpListener bound = LoopbackHttpListener.Start();
        int port = bound.Port;

        bound.Dispose();
        Action again = bound.Dispose;

        again.Should().NotThrow();
        using LoopbackHttpListener rebound = LoopbackHttpListener.Start(() => port, 1);
        rebound.Port.Should().Be(port);
    }

    [Fact]
    public void Dispose_never_throws_when_the_listener_was_already_closed()
    {
        LoopbackHttpListener bound = LoopbackHttpListener.Start();
        bound.Listener.Close();

        Action act = bound.Dispose;

        act.Should().NotThrow();
    }

    [Fact]
    public void Start_gives_up_after_the_bounded_number_of_attempts()
    {
        using HttpListener holder = new();
        TcpListener probe = new(IPAddress.Loopback, 0);
        probe.Start();
        int held = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        holder.Prefixes.Add($"http://127.0.0.1:{held}/");
        holder.Start();
        int calls = 0;

        Action act = () => LoopbackHttpListener.Start(() => { calls++; return held; }, 3);

        act.Should().Throw<HttpListenerException>();
        calls.Should().Be(3);
    }
}
