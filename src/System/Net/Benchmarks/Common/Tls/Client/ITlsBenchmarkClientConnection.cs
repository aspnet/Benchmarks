// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

namespace System.Net.Benchmarks.Tls;

internal interface ITlsBenchmarkClientConnection : IConnection
{
    Task<Stream> EstablishStreamAsync(TlsBenchmarkClientOptions options);
    void CompleteStreamWrites(Stream stream);
    Task DrainStreamAsync(Stream stream, bool discard = true);
}
