using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;

namespace EntglDb.Network;

/// <summary>
/// Context passed to a <see cref="INetworkMessageHandler"/> when a message is received from a remote peer.
/// </summary>
public interface IMessageHandlerContext
{
    /// <summary>
    /// The raw protobuf payload bytes of the incoming message.
    /// Use the corresponding protobuf parser (e.g. <c>MyRequest.Parser.ParseFrom(Payload)</c>) to deserialize.
    /// </summary>
    byte[] Payload { get; }

    /// <summary>
    /// The remote endpoint of the connected client.
    /// </summary>
    EndPoint? RemoteEndPoint { get; }

    /// <summary>
    /// The node id the remote peer presented in the handshake that the <see cref="Security.IAuthenticator"/>
    /// accepted on this connection. It is fixed by that handshake and never taken from a later message.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The id is what the peer <em>claimed</em> and the authenticator accepted together with its token: with
    /// the built-in <see cref="Security.ClusterKeyAuthenticator"/> every holder of the cluster token can claim
    /// any id, so it identifies a peer only as far as your <see cref="Security.IAuthenticator"/> makes it.
    /// </para>
    /// <para>
    /// The sync server never dispatches a message on a connection without an accepted handshake, so inside a
    /// handler this is never <c>null</c>. It is <c>null</c> only on a context that did not come from the sync
    /// server (a test double, for instance); a handler that makes access decisions on it should treat
    /// <c>null</c> as "not authenticated". The member has a default implementation so that existing
    /// implementations of this interface keep compiling and keep their binary compatibility.
    /// </para>
    /// </remarks>
    string? AuthenticatedNodeId => null;

    /// <summary>
    /// Cancellation token for the operation.
    /// </summary>
    CancellationToken CancellationToken { get; }

    /// <summary>
    /// Sends a message directly to the connected client on the current stream.
    /// Use this for streaming responses (e.g. multi-chunk transfers) where the handler
    /// writes its own response rather than returning a single <see cref="IMessage"/>.
    /// </summary>
    /// <param name="type">The raw wire message-type integer of the outgoing message.</param>
    /// <param name="message">The protobuf message to send.</param>
    /// <param name="useCompression">Whether to compress the message payload. Defaults to <c>false</c>.</param>
    Task SendMessageAsync(int type, IMessage message, bool useCompression = false);
}
