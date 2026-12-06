using EntglDb.Core.Network;
using EntglDb.Network.Protocol;
using EntglDb.Network.Proto;
using EntglDb.Network.Security;
using EntglDb.Services.FileTransfer;
using EntglDb.Services.FileTransfer.Proto;
using FluentAssertions;
using Google.Protobuf;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace EntglDb.Network.Tests
{
    /// <summary>
    /// The server must not hand a message to any <see cref="INetworkMessageHandler"/> until the peer has
    /// presented a token that the <see cref="IAuthenticator"/> accepted on that very connection.
    /// </summary>
    public class HandlerGateTests
    {
        private const string ClusterToken = "cluster-secret";
        private const int EchoRequestType = 40;
        private const int EchoResponseType = 41;
        private static readonly int HandshakeReqWire = (int)MessageType.HandshakeReq;
        private static readonly int HandshakeResWire = (int)MessageType.HandshakeRes;

        [Fact]
        public async Task NonHandshakeMessage_BeforeHandshake_IsNotDispatched_AndConnectionIsClosed()
        {
            await using var fixture = await GateFixture.StartAsync();
            using var raw = await RawClient.ConnectAsync(fixture.Port);

            await raw.SendAsync(EchoRequestType, new HandshakeResponse { NodeId = "anything" });

            (await raw.ReadOrClosedAsync()).Should().BeNull("the server must close the connection without replying");
            fixture.Echo.Invocations.Should().Be(0, "no handler may run for a peer that never handshook");
        }

        [Fact]
        public async Task UnregisteredMessageType_BeforeHandshake_IsClosedWithoutReply()
        {
            await using var fixture = await GateFixture.StartAsync();
            using var raw = await RawClient.ConnectAsync(fixture.Port);

            await raw.SendAsync(200, new HandshakeResponse());

            (await raw.ReadOrClosedAsync()).Should().BeNull();
        }

        [Fact]
        public async Task WrongToken_HandshakeIsRejected_AndLaterMessagesAreNotDispatched()
        {
            await using var fixture = await GateFixture.StartAsync();
            using var raw = await RawClient.ConnectAsync(fixture.Port);

            var reply = await raw.HandshakeAsync("intruder", "not-the-token");
            reply.Should().NotBeNull();
            reply!.Accepted.Should().BeFalse();

            // The server may already have torn the socket down, so a failing write is as good as a closed read.
            try { await raw.SendAsync(EchoRequestType, new HandshakeResponse { NodeId = "x" }); }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException) { }

            (await raw.ReadOrClosedAsync()).Should().BeNull();
            fixture.Echo.Invocations.Should().Be(0);
        }

        [Fact]
        public async Task CorrectToken_HandlerRuns_AndAnswers()
        {
            await using var fixture = await GateFixture.StartAsync();
            using var raw = await RawClient.ConnectAsync(fixture.Port);

            (await raw.HandshakeAsync("node-a", ClusterToken))!.Accepted.Should().BeTrue();
            await raw.SendAsync(EchoRequestType, new HandshakeResponse { NodeId = "ping" });

            var reply = await raw.ReadOrClosedAsync();
            reply.Should().NotBeNull();
            reply!.Value.Type.Should().Be(EchoResponseType);
            fixture.Echo.Invocations.Should().Be(1);
        }

        [Fact]
        public async Task FileTransferRequest_WithoutHandshake_IsRefused_AndProviderIsNeverAsked()
        {
            var provider = new CountingFileProvider();
            await using var fixture = await GateFixture.StartAsync(fileProvider: provider);
            using var raw = await RawClient.ConnectAsync(fixture.Port);

            await raw.SendAsync((int)FileTransferMessageType.FileQueryReq, new FileQueryRequest { FileId = "payroll.xlsx" });
            (await raw.ReadOrClosedAsync()).Should().BeNull();

            using var raw2 = await RawClient.ConnectAsync(fixture.Port);
            await raw2.SendAsync((int)FileTransferMessageType.FileDownloadReq, new FileDownloadRequest { FileId = "payroll.xlsx" });
            (await raw2.ReadOrClosedAsync()).Should().BeNull();

            provider.Calls.Should().Be(0);
        }

        [Fact]
        public async Task FileTransferRequest_AfterHandshake_ReachesTheProvider()
        {
            var provider = new CountingFileProvider();
            await using var fixture = await GateFixture.StartAsync(fileProvider: provider);
            using var raw = await RawClient.ConnectAsync(fixture.Port);

            (await raw.HandshakeAsync("node-a", ClusterToken))!.Accepted.Should().BeTrue();
            await raw.SendAsync((int)FileTransferMessageType.FileQueryReq, new FileQueryRequest { FileId = "payroll.xlsx" });

            var reply = await raw.ReadOrClosedAsync();
            reply.Should().NotBeNull();
            reply!.Value.Type.Should().Be((int)FileTransferMessageType.FileQueryRes);
            provider.Calls.Should().Be(1);
        }

        [Fact]
        public async Task ConcurrentConnections_DoNotShareHandshakeState()
        {
            await using var fixture = await GateFixture.StartAsync();
            using var authenticated = await RawClient.ConnectAsync(fixture.Port);
            using var stranger = await RawClient.ConnectAsync(fixture.Port);

            (await authenticated.HandshakeAsync("node-a", ClusterToken))!.Accepted.Should().BeTrue();

            await stranger.SendAsync(EchoRequestType, new HandshakeResponse { NodeId = "ping" });
            (await stranger.ReadOrClosedAsync()).Should().BeNull("the other connection's handshake must not count for this one");

            await authenticated.SendAsync(EchoRequestType, new HandshakeResponse { NodeId = "ping" });
            (await authenticated.ReadOrClosedAsync()).Should().NotBeNull();
            fixture.Echo.Invocations.Should().Be(1);
        }

        [Fact]
        public async Task Handler_SeesTheNodeIdThatTheAuthenticatorValidated_NotOneFromALaterMessage()
        {
            await using var fixture = await GateFixture.StartAsync();
            using var raw = await RawClient.ConnectAsync(fixture.Port);

            (await raw.HandshakeAsync("node-a", ClusterToken))!.Accepted.Should().BeTrue();

            // The payload claims to be somebody else; only the handshake counts.
            await raw.SendAsync(EchoRequestType, new HandshakeResponse { NodeId = "node-forged", Accepted = true });
            var reply = await raw.ReadOrClosedAsync();

            HandshakeResponse.Parser.ParseFrom(reply!.Value.Payload).NodeId.Should().Be("node-a");
            fixture.Echo.SeenNodeIds.Should().Equal("node-a");
            fixture.Authenticator.ValidatedNodeIds.Should().Equal("node-a");
        }

        [Fact]
        public async Task SecondHandshake_WithValidToken_ReplacesTheIdentity()
        {
            await using var fixture = await GateFixture.StartAsync();
            using var raw = await RawClient.ConnectAsync(fixture.Port);

            (await raw.HandshakeAsync("node-a", ClusterToken))!.Accepted.Should().BeTrue();
            await raw.SendAsync(EchoRequestType, new HandshakeResponse());
            (await raw.ReadOrClosedAsync()).Should().NotBeNull();

            (await raw.HandshakeAsync("node-b", ClusterToken))!.Accepted.Should().BeTrue();
            await raw.SendAsync(EchoRequestType, new HandshakeResponse());
            (await raw.ReadOrClosedAsync()).Should().NotBeNull();

            fixture.Echo.SeenNodeIds.Should().Equal("node-a", "node-b");
        }

        [Fact]
        public async Task SecondHandshake_WithWrongToken_ClosesTheConnection_AndLaterMessagesAreNotDispatched()
        {
            await using var fixture = await GateFixture.StartAsync();
            using var raw = await RawClient.ConnectAsync(fixture.Port);

            (await raw.HandshakeAsync("node-a", ClusterToken))!.Accepted.Should().BeTrue();

            var second = await raw.HandshakeAsync("node-b", "wrong");
            second.Should().NotBeNull();
            second!.Accepted.Should().BeFalse();

            try { await raw.SendAsync(EchoRequestType, new HandshakeResponse()); }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException) { }

            (await raw.ReadOrClosedAsync()).Should().BeNull();
            fixture.Echo.Invocations.Should().Be(0);
        }

        [Fact]
        public async Task ConcurrentConnections_EachHandlerCallSeesItsOwnNodeId()
        {
            await using var fixture = await GateFixture.StartAsync();
            using var a = await RawClient.ConnectAsync(fixture.Port);
            using var b = await RawClient.ConnectAsync(fixture.Port);

            (await a.HandshakeAsync("node-a", ClusterToken))!.Accepted.Should().BeTrue();
            (await b.HandshakeAsync("node-b", ClusterToken))!.Accepted.Should().BeTrue();

            for (var i = 0; i < 5; i++)
            {
                await a.SendAsync(EchoRequestType, new HandshakeResponse());
                await b.SendAsync(EchoRequestType, new HandshakeResponse());

                var replyA = await a.ReadOrClosedAsync();
                var replyB = await b.ReadOrClosedAsync();

                HandshakeResponse.Parser.ParseFrom(replyA!.Value.Payload).NodeId.Should().Be("node-a");
                HandshakeResponse.Parser.ParseFrom(replyB!.Value.Payload).NodeId.Should().Be("node-b");
            }
        }

        [Fact]
        public void ExistingContextImplementations_StillCompile_AndReportNoIdentity()
        {
            IMessageHandlerContext context = new BareContext();

            context.AuthenticatedNodeId.Should().BeNull();
        }

        // ---------------------------------------------------------------------------------------------

        private sealed class CountingFileProvider : IFileProvider
        {
            private int _calls;
            public int Calls => Volatile.Read(ref _calls);

            public Task<FileTransferInfo?> GetInfoAsync(string fileId, CancellationToken ct = default)
            {
                Interlocked.Increment(ref _calls);
                return Task.FromResult<FileTransferInfo?>(new FileTransferInfo { FileId = fileId, FileName = fileId, SizeBytes = 3 });
            }

            public Task<Stream?> OpenReadAsync(string fileId, CancellationToken ct = default)
            {
                Interlocked.Increment(ref _calls);
                return Task.FromResult<Stream?>(new MemoryStream(new byte[] { 1, 2, 3 }));
            }
        }

        private sealed class EchoHandler : INetworkMessageHandler
        {
            private int _invocations;
            public int Invocations => Volatile.Read(ref _invocations);

            public ConcurrentQueue<string?> SeenNodeIds { get; } = new();

            public int MessageType => EchoRequestType;

            public Task<(IMessage? Response, int ResponseType)> HandleAsync(IMessageHandlerContext context)
            {
                Interlocked.Increment(ref _invocations);
                SeenNodeIds.Enqueue(context.AuthenticatedNodeId);
                IMessage response = new HandshakeResponse { NodeId = context.AuthenticatedNodeId ?? "<none>" };
                return Task.FromResult<(IMessage?, int)>((response, EchoResponseType));
            }
        }

        private sealed class RecordingAuthenticator : IAuthenticator
        {
            private readonly ClusterKeyAuthenticator _inner;
            public ConcurrentQueue<string> ValidatedNodeIds { get; } = new();

            public RecordingAuthenticator(IPeerNodeConfigurationProvider config) => _inner = new ClusterKeyAuthenticator(config);

            public async Task<bool> ValidateAsync(string nodeId, string token)
            {
                var ok = await _inner.ValidateAsync(nodeId, token);
                if (ok) ValidatedNodeIds.Enqueue(nodeId);
                return ok;
            }
        }

        private sealed class BareContext : IMessageHandlerContext
        {
            public byte[] Payload => Array.Empty<byte>();
            public System.Net.EndPoint? RemoteEndPoint => null;
            public CancellationToken CancellationToken => CancellationToken.None;
            public Task SendMessageAsync(int type, IMessage message, bool useCompression = false) => Task.CompletedTask;
        }

        private sealed class ConfigProvider : IPeerNodeConfigurationProvider
        {
            public event PeerNodeConfigurationChangedEventHandler? ConfigurationChanged { add { } remove { } }

            public Task<PeerNodeConfiguration> GetConfiguration() => Task.FromResult(new PeerNodeConfiguration
            {
                NodeId = "server-node",
                AuthToken = ClusterToken,
                TcpPort = 0
            });
        }

        private sealed class GateFixture : IAsyncDisposable
        {
            private readonly TcpSyncServer _server;
            private readonly ServiceProvider _services;

            public EchoHandler Echo { get; }
            public RecordingAuthenticator Authenticator { get; }
            public int Port { get; }

            private GateFixture(TcpSyncServer server, ServiceProvider services, EchoHandler echo, RecordingAuthenticator authenticator, int port)
            {
                _server = server;
                _services = services;
                Echo = echo;
                Authenticator = authenticator;
                Port = port;
            }

            public static async Task<GateFixture> StartAsync(IFileProvider? fileProvider = null)
            {
                var echo = new EchoHandler();

                var services = new ServiceCollection();
                services.AddLogging();
                services.AddEntglDbFileTransfer();
                if (fileProvider != null) services.AddSingleton(fileProvider);
                services.AddSingleton<INetworkMessageHandler>(echo);
                var provider = services.BuildServiceProvider();

                var config = new ConfigProvider();
                var authenticator = new RecordingAuthenticator(config);
                var server = new TcpSyncServer(
                    null,
                    config,
                    NullLogger<TcpSyncServer>.Instance,
                    authenticator,
                    new SecureHandshakeService(),
                    provider.GetServices<INetworkMessageHandler>().ToList());

                await server.Start();
                var port = server.ListeningPort ?? throw new InvalidOperationException("Server not started");
                return new GateFixture(server, provider, echo, authenticator, port);
            }

            public async ValueTask DisposeAsync()
            {
                await _server.Stop();
                await _services.DisposeAsync();
            }
        }

        /// <summary>A hand-driven client: completes the ECDH exchange, then sends whatever the test says.</summary>
        private sealed class RawClient : IDisposable
        {
            private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

            private readonly TcpClient _tcp;
            private readonly NetworkStream _stream;
            private readonly ProtocolHandler _protocol = new(NullLogger.Instance);
            private readonly CipherState? _cipher;

            private RawClient(TcpClient tcp, NetworkStream stream, CipherState? cipher)
            {
                _tcp = tcp;
                _stream = stream;
                _cipher = cipher;
            }

            public static async Task<RawClient> ConnectAsync(int port)
            {
                var tcp = new TcpClient { NoDelay = true };
                await tcp.ConnectAsync("127.0.0.1", port);
                var stream = tcp.GetStream();
                var cipher = await new SecureHandshakeService().HandshakeAsync(stream, true, "raw-client", CancellationToken.None);
                return new RawClient(tcp, stream, cipher);
            }

            public Task SendAsync(int type, IMessage message)
                => _protocol.SendMessageAsync(_stream, type, message, false, _cipher);

            public async Task<HandshakeResponse?> HandshakeAsync(string nodeId, string token)
            {
                await SendAsync(HandshakeReqWire, new HandshakeRequest { NodeId = nodeId, AuthToken = token });
                var reply = await ReadOrClosedAsync();
                if (reply == null || reply.Value.Type != HandshakeResWire) return null;
                return HandshakeResponse.Parser.ParseFrom(reply.Value.Payload);
            }

            /// <summary>The next message, or <c>null</c> if the server closed the connection instead.</summary>
            public async Task<(int Type, byte[] Payload)?> ReadOrClosedAsync()
            {
                using var cts = new CancellationTokenSource(ReadTimeout);
                try
                {
                    var (type, payload) = await _protocol.ReadMessageAsync(_stream, _cipher, cts.Token);
                    if (type == (int)MessageType.Unknown) return null;
                    return (type, payload);
                }
                catch (Exception ex) when (ex is IOException or SocketException or EndOfStreamException or ObjectDisposedException)
                {
                    return null;
                }
            }

            public void Dispose()
            {
                _stream.Dispose();
                _tcp.Dispose();
            }
        }
    }
}
