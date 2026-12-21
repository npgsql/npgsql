using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Npgsql.Internal;

namespace Npgsql.Tests.Support;

class PgPostmasterMock : IAsyncDisposable
{
    const int ReadBufferSize = 8192;
    const int WriteBufferSize = 8192;
    const int CancelRequestCode = 1234 << 16 | 5678;
    const int SslRequest = 80877103;
    const int GssRequest = 80877104;

    static readonly Encoding Encoding = NpgsqlWriteBuffer.UTF8Encoding;
    static readonly Encoding RelaxedEncoding = NpgsqlWriteBuffer.RelaxedUTF8Encoding;

    readonly Socket _socket;
    readonly List<PgServerMock> _allServers = [];
    bool _acceptingClients;
    Task? _acceptClientsTask;
    int _processIdCounter;

    readonly bool _completeCancellationImmediately;
    readonly string? _startupErrorCode;
    readonly bool _breakOnGssEncryptionRequest;
    readonly EncryptionResponse _sslResponse;
    readonly EncryptionResponse _gssResponse;
    readonly string _serverVersion;
    readonly List<Stream> _stalledStreams = [];

    int _gssRequestCount;
    int _sslRequestCount;
    int _startupMessageCount;

    ChannelWriter<Task<ServerOrCancellationRequest>> _pendingRequestsWriter { get; }
    ChannelReader<Task<ServerOrCancellationRequest>> _pendingRequestsReader { get; }

    /// <summary>
    /// The number of GSSENCRequest messages received.
    /// </summary>
    internal int GssRequestCount => Volatile.Read(ref _gssRequestCount);

    /// <summary>
    /// The number of SSLRequest messages received.
    /// </summary>
    internal int SslRequestCount => Volatile.Read(ref _sslRequestCount);

    /// <summary>
    /// The number of startup messages received, i.e. the number of login attempts (cancellation requests excluded).
    /// </summary>
    internal int StartupMessageCount => Volatile.Read(ref _startupMessageCount);

    internal string ConnectionString { get; }
    internal string Host { get; }
    internal int Port { get; }

    volatile MockState _state;

    internal MockState State
    {
        get => _state;
        set => _state = value;
    }

    int _connectionCount;

    /// <summary>
    /// The number of TCP connections accepted, cancellation requests included.
    /// </summary>
    internal int ConnectionCount => Volatile.Read(ref _connectionCount);

    internal static PgPostmasterMock Start(
        string? connectionString = null,
        bool completeCancellationImmediately = true,
        MockState state = MockState.MultipleHostsDisabled,
        string? startupErrorCode = null,
        bool breakOnGssEncryptionRequest = false,
        string serverVersion = PgServerMock.DefaultServerVersion,
        EncryptionResponse sslResponse = EncryptionResponse.Decline,
        EncryptionResponse gssResponse = EncryptionResponse.Decline)
    {
        var mock = new PgPostmasterMock(
            connectionString, completeCancellationImmediately, state, startupErrorCode, breakOnGssEncryptionRequest, serverVersion,
            sslResponse, gssResponse);
        mock.AcceptClients();
        return mock;
    }

    internal PgPostmasterMock(
        string? connectionString = null,
        bool completeCancellationImmediately = true,
        MockState state = MockState.MultipleHostsDisabled,
        string? startupErrorCode = null,
        bool breakOnGssEncryptionRequest = false,
        string serverVersion = PgServerMock.DefaultServerVersion,
        EncryptionResponse sslResponse = EncryptionResponse.Decline,
        EncryptionResponse gssResponse = EncryptionResponse.Decline)
    {
        var pendingRequestsChannel = Channel.CreateUnbounded<Task<ServerOrCancellationRequest>>();
        _pendingRequestsReader = pendingRequestsChannel.Reader;
        _pendingRequestsWriter = pendingRequestsChannel.Writer;

        var connectionStringBuilder = new NpgsqlConnectionStringBuilder(connectionString);

        _completeCancellationImmediately = completeCancellationImmediately;
        State = state;
        _startupErrorCode = startupErrorCode;
        _breakOnGssEncryptionRequest = breakOnGssEncryptionRequest;
        _sslResponse = sslResponse;
        _gssResponse = gssResponse;
        _serverVersion = serverVersion;

        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var endpoint = new IPEndPoint(IPAddress.Loopback, 0);
        _socket.Bind(endpoint);

        var localEndPoint = (IPEndPoint)_socket.LocalEndPoint!;
        Host = localEndPoint.Address.ToString();
        Port = localEndPoint.Port;
        connectionStringBuilder.Host = Host;
        connectionStringBuilder.Port = Port;
#pragma warning disable CS0618 // Type or member is obsolete
        connectionStringBuilder.ServerCompatibilityMode = ServerCompatibilityMode.NoTypeLoading;
#pragma warning restore CS0618 // Type or member is obsolete
        ConnectionString = connectionStringBuilder.ConnectionString;

        _socket.Listen(5);
    }

    public NpgsqlDataSource CreateDataSource(Action<NpgsqlDataSourceBuilder>? configure = null)
    {
        var builder = new NpgsqlDataSourceBuilder(ConnectionString);
        configure?.Invoke(builder);
        return builder.Build();
    }

    void AcceptClients()
    {
        _acceptingClients = true;
        _acceptClientsTask = DoAcceptClients();

        async Task DoAcceptClients()
        {
            while (true)
            {
                var serverOrCancellationRequest = await Accept(_completeCancellationImmediately);
                if (serverOrCancellationRequest.Server is { } server)
                {
                    // Hand off the new server to the client test only once startup is complete, to avoid reading/writing in parallel
                    // during startup. Don't wait for all this to complete - continue to accept other connections in case that's needed.
                    if (string.IsNullOrEmpty(_startupErrorCode))
                    {
                        // We may be accepting (and starting up) multiple connections in parallel, but some tests assume we return
                        // server connections in FIFO. As a result, we enqueue immediately into the _pendingRequestsWriter channel,
                        // but we enqueue a Task which represents the Startup completing.
                        await _pendingRequestsWriter.WriteAsync(Task.Run(async () =>
                        {
                            await server.Startup(State, _serverVersion);
                            return serverOrCancellationRequest;
                        }));
                    }
                    else
                        _ = server.FailedStartup(_startupErrorCode);
                }
                else
                {
                    await _pendingRequestsWriter.WriteAsync(Task.FromResult(serverOrCancellationRequest));
                }
            }

            // ReSharper disable once FunctionNeverReturns
        }
    }

    async Task<ServerOrCancellationRequest> Accept(bool completeCancellationImmediately)
    {
        var clientSocket = await _socket.AcceptAsync();
        Interlocked.Increment(ref _connectionCount);

        var stream = new NetworkStream(clientSocket, true);
        var readBuffer = new NpgsqlReadBuffer(null!, stream, clientSocket, ReadBufferSize, Encoding,
            RelaxedEncoding);
        var writeBuffer = new NpgsqlWriteBuffer(null!, stream, clientSocket, WriteBufferSize, Encoding);
        writeBuffer.MessageLengthValidation = false;

        await readBuffer.EnsureAsync(4);
        var len = readBuffer.ReadInt32();
        await readBuffer.EnsureAsync(len - 4);

        var request = readBuffer.ReadInt32();
        if (request == GssRequest)
        {
            Interlocked.Increment(ref _gssRequestCount);

            if (_breakOnGssEncryptionRequest)
            {
                readBuffer.Dispose();
                writeBuffer.Dispose();
                await stream.DisposeAsync();
                return default;
            }

            if (_gssResponse != EncryptionResponse.Decline)
                return await RespondToEncryptionRequest(_gssResponse, (byte)'G', stream, writeBuffer);

            writeBuffer.WriteByte((byte)'N');
            await writeBuffer.Flush(async: true);

            await readBuffer.EnsureAsync(4);
            len = readBuffer.ReadInt32();
            await readBuffer.EnsureAsync(len - 4);
            request = readBuffer.ReadInt32();
        }

        if (request == SslRequest)
        {
            Interlocked.Increment(ref _sslRequestCount);

            if (_sslResponse != EncryptionResponse.Decline)
                return await RespondToEncryptionRequest(_sslResponse, (byte)'S', stream, writeBuffer);

            writeBuffer.WriteByte((byte)'N');
            await writeBuffer.Flush(async: true);

            await readBuffer.EnsureAsync(4);
            len = readBuffer.ReadInt32();
            await readBuffer.EnsureAsync(len - 4);
            request = readBuffer.ReadInt32();
        }

        if (request == CancelRequestCode)
        {
            var cancellationRequest = new PgCancellationRequest(readBuffer, writeBuffer, stream, readBuffer.ReadInt32(), readBuffer.ReadInt32());
            if (completeCancellationImmediately)
            {
                cancellationRequest.Complete();
            }

            return new ServerOrCancellationRequest(cancellationRequest);
        }

        // This is not a cancellation, "spawn" a new server
        Interlocked.Increment(ref _startupMessageCount);
        readBuffer.ReadPosition -= 8;
        var server = new PgServerMock(stream, readBuffer, writeBuffer, ++_processIdCounter);
        _allServers.Add(server);
        return new ServerOrCancellationRequest(server);
    }

    async Task<ServerOrCancellationRequest> RespondToEncryptionRequest(
        EncryptionResponse response, byte acceptByte, NetworkStream stream, NpgsqlWriteBuffer writeBuffer)
    {
        if (response != EncryptionResponse.AcceptAndStall)
            throw new ArgumentOutOfRangeException(nameof(response), response, null);

        // Agree to encrypt, then never take part in the handshake (and never close the connection)
        writeBuffer.WriteByte(acceptByte);
        await writeBuffer.Flush(async: true);
        lock (_stalledStreams)
            _stalledStreams.Add(stream);
        return default;
    }

    internal async Task<PgServerMock> AcceptServer(bool completeCancellationImmediately = true)
    {
        if (_acceptingClients)
            throw new InvalidOperationException($"Already accepting clients via {nameof(AcceptClients)}");
        var serverOrCancellationRequest = await Accept(completeCancellationImmediately);
        if (serverOrCancellationRequest.Server is null)
            throw new InvalidOperationException("Expected a server connection but got a cancellation request instead");
        return serverOrCancellationRequest.Server;
    }

    internal async Task<PgCancellationRequest> AcceptCancellationRequest()
    {
        if (_acceptingClients)
            throw new InvalidOperationException($"Already accepting clients via {nameof(AcceptClients)}");
        var serverOrCancellationRequest = await Accept(completeCancellationImmediately: true);
        if (serverOrCancellationRequest.CancellationRequest is null)
            throw new InvalidOperationException("Expected a cancellation request but got a server connection instead");
        return serverOrCancellationRequest.CancellationRequest;
    }

    internal async ValueTask<PgServerMock> WaitForServerConnection()
    {
        var serverOrCancellationRequest = await await _pendingRequestsReader.ReadAsync();
        if (serverOrCancellationRequest.Server is null)
            throw new InvalidOperationException("Expected a server connection but got a cancellation request instead");
        return serverOrCancellationRequest.Server;
    }

    internal async ValueTask<PgCancellationRequest> WaitForCancellationRequest()
    {
        var serverOrCancellationRequest = await await _pendingRequestsReader.ReadAsync();
        if (serverOrCancellationRequest.CancellationRequest is null)
            throw new InvalidOperationException("Expected cancellation request but got a server connection instead");
        return serverOrCancellationRequest.CancellationRequest;
    }

    internal async ValueTask SkipNextConnection() => await _pendingRequestsReader.ReadAsync();

    public async ValueTask DisposeAsync()
    {
        var endpoint = _socket.LocalEndPoint as IPEndPoint;
        Debug.Assert(endpoint is not null);

        // Stop accepting new connections
        _socket.Dispose();
        try
        {
            var acceptTask = _acceptClientsTask;
            if (acceptTask != null)
                await acceptTask;
        }
        catch
        {
            // Swallow all exceptions
        }

        // Destroy all servers created by this postmaster
        foreach (var server in _allServers)
            server.Dispose();

        Stream[] stalledStreams;
        lock (_stalledStreams)
            stalledStreams = _stalledStreams.ToArray();
        foreach (var stream in stalledStreams)
            await stream.DisposeAsync();
    }

    internal readonly struct ServerOrCancellationRequest
    {
        public ServerOrCancellationRequest(PgServerMock server)
        {
            Server = server;
            CancellationRequest = null;
        }

        public ServerOrCancellationRequest(PgCancellationRequest cancellationRequest)
        {
            Server = null;
            CancellationRequest = cancellationRequest;
        }

        internal PgServerMock? Server { get; }
        internal PgCancellationRequest? CancellationRequest { get; }
    }
}

/// <summary>
/// How <see cref="PgPostmasterMock"/> answers an SSLRequest or GSSENCRequest.
/// </summary>
public enum EncryptionResponse
{
    /// <summary>Answer <c>N</c>: the server doesn't support the encryption, the client continues unencrypted.</summary>
    Decline = 0,
    /// <summary>Answer <c>S</c> (or <c>G</c>), then never take part in the TLS (or GSS) handshake.</summary>
    AcceptAndStall = 1
}

public enum MockState
{
    MultipleHostsDisabled = 0,
    Primary = 1,
    PrimaryReadOnly = 2,
    Standby = 3
}
