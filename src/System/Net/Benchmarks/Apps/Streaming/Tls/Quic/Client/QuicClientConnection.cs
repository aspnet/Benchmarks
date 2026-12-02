// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System.Diagnostics;
using System.Net.Quic;

namespace System.Net.Benchmarks.Tls.QuicBenchmark;

internal class QuicClientConnection(QuicConnection _connection) : ITlsBenchmarkClientConnection
{
    private static readonly byte[] s_byteBuf = [ 42 ];

    public bool IsMultiplexed => true;

    public async Task<Stream> EstablishStreamAsync(TlsBenchmarkClientOptions options)
    {
        var stream = await _connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional);
        if (options.SendBufferSize == 0) // we must send at least one byte to open the stream on the wire
        {
            await stream.WriteAsync(s_byteBuf).ConfigureAwait(false);
        }
        return stream;
    }

    public void CompleteStreamWrites(Stream stream)
    {
        Debug.Assert(stream is QuicStream);
        var quicStream = (QuicStream)stream;
        quicStream.CompleteWrites();
    }

    public ValueTask DisposeAsync() => _connection.DisposeAsync();

    public async Task DrainStreamAsync(Stream stream, bool discard = true)
    {
        var buffer = new byte[512];

        int bytesRead;
        do
        {
            bytesRead = await stream.ReadAsync(buffer).ConfigureAwait(false);
            if (bytesRead > 0 && !discard)
            {
                throw new Exception("Received unexpected data.");
            }
        } while (bytesRead > 0);
    }
}
