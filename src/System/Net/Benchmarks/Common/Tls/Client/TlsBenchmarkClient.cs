// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System.Diagnostics;
using System.Net.Security;

namespace System.Net.Benchmarks.Tls;

internal abstract class TlsBenchmarkClient<TConnection, TConnectionOptions, TOptions> : BenchmarkClient<TOptions>
    where TConnection : ITlsBenchmarkClientConnection
    where TOptions : TlsBenchmarkClientOptions, new()
{
    protected abstract TConnectionOptions CreateClientConnectionOptions(TOptions options);
    protected abstract Task<TConnection> EstablishConnectionAsync(TConnectionOptions connectionOptions, TOptions options);
    protected override Task RunScenarioAsync(TOptions options, CancellationToken cancellationToken)
    {
        var connectionOptions = CreateClientConnectionOptions(options);
        return options.Scenario switch
        {
            TlsBenchmarkScenario.Handshake => RunHandshakeScenario(connectionOptions, options, cancellationToken),
            TlsBenchmarkScenario.ReadWrite => RunReadWriteScenario(connectionOptions, options, cancellationToken),
            TlsBenchmarkScenario.Rps => RunRpsScenario(connectionOptions, options, cancellationToken),
            _ => throw new InvalidOperationException($"Unknown scenario: {options.Scenario}")
        };
    }

    internal record ReadWriteMetrics(double BytesReadPerSecond, double BytesWrittenPerSecond);

    private async Task RunHandshakeScenario(TConnectionOptions connectionOptions, TOptions options, CancellationToken cancellationToken)
    {
        var tasks = new List<Task<List<double>>>(options.Connections);
        for (var i = 0; i < options.Connections; i++)
        {
            tasks.Add(HandshakeScenario(EstablishConnectionAsync, connectionOptions, options));
        }

        var metrics = await Task.WhenAll(tasks).WaitAsync(cancellationToken).ConfigureAwait(false);
        LogMetricPercentiles(MetricName.Handshake, "Handshake duration (ms)", metrics.SelectMany(x => x).ToList());
    }

    private async Task RunReadWriteScenario(TConnectionOptions connectionOptions, TOptions options, CancellationToken cancellationToken)
    {
        var connections = new ITlsBenchmarkClientConnection[options.Connections];
        var tasks = new List<Task<ReadWriteMetrics>>(options.Connections * options.Streams);
        for (var i = 0; i < options.Connections; i++)
        {
            connections[i] = await EstablishConnectionAsync(connectionOptions, options).ConfigureAwait(false);
        }
        for (var i = 0; i < options.Connections; i++)
        {
            for (var j = 0; j < options.Streams; j++)
            {
                tasks.Add(ReadWriteScenario(connections[i], options));
            }
        }

        var metrics = await Task.WhenAll(tasks).WaitAsync(cancellationToken).ConfigureAwait(false);
        LogMetric(MetricName.Read + MetricName.Mean, "Read B/s - mean", metrics.Sum(x => x.BytesReadPerSecond));
        LogMetric(MetricName.Write + MetricName.Mean, "Write B/s - mean", metrics.Sum(x => x.BytesWrittenPerSecond));

        foreach (var connection in connections)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task RunRpsScenario(TConnectionOptions connectionOptions, TOptions options, CancellationToken cancellationToken)
    {
        var connections = new ITlsBenchmarkClientConnection[options.Connections];
        var tasks = new List<Task<(double Rps, long Errors)>>(options.Connections * options.Streams);
        for (var i = 0; i < options.Connections; i++)
        {
            connections[i] = await EstablishConnectionAsync(connectionOptions, options).ConfigureAwait(false);
        }
        for (var i = 0; i < options.Connections; i++)
        {
            for (var j = 0; j < options.Streams; j++)
            {
                tasks.Add(RpsScenario(connections[i], options));
            }
        }

        var metrics = await Task.WhenAll(tasks).WaitAsync(cancellationToken).ConfigureAwait(false);
        LogMetric(MetricName.Rps + MetricName.Mean, "RPS - mean", metrics.Sum(x => x.Rps));
        if (metrics.Any(x => x.Errors > 0))
        {
            LogMetric(MetricName.Errors, "Errors", metrics.Sum(x => x.Errors), "n0");
        }

        foreach (var connection in connections)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<List<double>> HandshakeScenario(Func<TConnectionOptions, TOptions, Task<TConnection>> establishConnectionAsync, TConnectionOptions connectionOptions, TOptions options)
    {
        var values = new List<double>((int)options.Duration.TotalMilliseconds);
        var isWarmup = true;
        var sw = Stopwatch.StartNew();
        while (IsRunning)
        {
            if (isWarmup && !IsWarmup)
            {
                isWarmup = false;
                values.Clear();
                OnWarmupCompleted();
            }
            sw.Restart();
            var connection = await establishConnectionAsync(connectionOptions, options).ConfigureAwait(false);
            await using var _ = connection.ConfigureAwait(false);
            var elapsedMs = sw.ElapsedTicks * 1000.0 / Stopwatch.Frequency;
            values.Add(elapsedMs);
        }
        return values;
    }

    private static async Task<ReadWriteMetrics> ReadWriteScenario(ITlsBenchmarkClientConnection connection, TlsBenchmarkClientOptions options)
    {
        var stream = await connection.EstablishStreamAsync(options).ConfigureAwait(false);
        await using var _ = stream.ConfigureAwait(false);

        // spawn the reading and writing tasks on the thread pool, note that if we were to use
        //     var writeTask = WritingTask(stream, options.SendBufferSize);
        // then it could end up writing a lot of data until it finally suspended control back to this function.
        var writeTask = Task.Run(() => WritingTask(stream, options.SendBufferSize));
        var readTask = Task.Run(() => ReadingTask(stream, options.ReceiveBufferSize));

        await Task.WhenAll(writeTask, readTask).ConfigureAwait(false);
        return new ReadWriteMetrics(BytesReadPerSecond: await readTask, BytesWrittenPerSecond: await writeTask);

        async Task<double> WritingTask(Stream stream, int bufferSize)
        {
            if (bufferSize == 0)
            {
                return 0;
            }

            var sendBuffer = new byte[bufferSize];
            var sw = Stopwatch.StartNew();
            var isWarmup = true;

            long bytesWritten = 0;

            while (IsRunning)
            {
                if (isWarmup && !IsWarmup)
                {
                    isWarmup = false;
                    bytesWritten = 0;
                    OnWarmupCompleted();
                    sw.Restart();
                }

                await stream.WriteAsync(sendBuffer, default).ConfigureAwait(false);
                bytesWritten += bufferSize;
            }
            connection.CompleteStreamWrites(stream);

            sw.Stop();
            var elapsed = sw.ElapsedTicks * 1.0 / Stopwatch.Frequency;
            return bytesWritten / elapsed;
        }

        async Task<double> ReadingTask(Stream stream, int bufferSize)
        {
            if (bufferSize == 0)
            {
                return 0;
            }

            var recvBuffer = new byte[bufferSize];
            var sw = Stopwatch.StartNew();
            var isWarmup = true;

            long bytesRead = 0;

            while (IsRunning)
            {
                if (isWarmup && !IsWarmup)
                {
                    if (bytesRead == 0)
                    {
                        throw new Exception($"No bytes read during warmup.");
                    }
                    isWarmup = false;
                    bytesRead = 0;
                    OnWarmupCompleted();
                    sw.Restart();
                }

                bytesRead += await stream.ReadAsync(recvBuffer, default).ConfigureAwait(false);
            }
            await connection.DrainStreamAsync(stream).ConfigureAwait(false);

            sw.Stop();
            var elapsed = sw.ElapsedTicks * 1.0 / Stopwatch.Frequency;
            return bytesRead / elapsed;
        }
    }

    private static async Task<(double Rps, long Errors)> RpsScenario(ITlsBenchmarkClientConnection connection, TlsBenchmarkClientOptions options)
    {
        var stream = await connection.EstablishStreamAsync(options).ConfigureAwait(false);
        await using var _ = stream.ConfigureAwait(false);

        var sendBuffer = new byte[options.SendBufferSize];
        var receiveBuffer = new byte[options.ReceiveBufferSize];

        long successRequests = 0;
        long exceptionRequests = 0;

        var isWarmup = true;
        var sw = Stopwatch.StartNew();

        while (IsRunning)
        {
            if (isWarmup && !IsWarmup)
            {
                if (successRequests == 0)
                {
                    throw new Exception($"No successful requests during warmup.");
                }
                isWarmup = false;
                successRequests = 0;
                exceptionRequests = 0;
                OnWarmupCompleted();
                sw.Restart();
            }

            try
            {
                await stream.WriteAsync(sendBuffer, default).ConfigureAwait(false);
                await stream.ReadExactlyAsync(receiveBuffer, 0, receiveBuffer.Length, default).ConfigureAwait(false);
                successRequests++;
            }
            catch (Exception ex)
            {
                Log("Exception: " + ex);
                exceptionRequests++;
            }
        }

        connection.CompleteStreamWrites(stream);
        await connection.DrainStreamAsync(stream, discard: false).ConfigureAwait(false);

        var elapsed = sw.ElapsedTicks * 1.0 / Stopwatch.Frequency;
        return (successRequests / elapsed, exceptionRequests);
    }

    protected static SslClientAuthenticationOptions CreateSslClientAuthenticationOptions(TlsBenchmarkClientOptions options)
    {
        var sslOptions = new SslClientAuthenticationOptions
        {
            TargetHost = options.TlsHostName ?? options.Hostname,
            RemoteCertificateValidationCallback = delegate { return true; },
            ApplicationProtocols = [
                options.Scenario switch {
                    TlsBenchmarkScenario.ReadWrite => ApplicationProtocolConstants.ReadWrite,
                    TlsBenchmarkScenario.Handshake => ApplicationProtocolConstants.Handshake,
                    TlsBenchmarkScenario.Rps => ApplicationProtocolConstants.Rps,
                    _ => throw new Exception("Unknown scenario")
                }
            ],
            CertificateRevocationCheckMode = options.CertificateRevocationCheckMode,
        };

        if (options.ClientCertificate != null)
        {
            switch (options.CertificateSelection)
            {
                case ClientCertSelectionType.Collection:
                    sslOptions.ClientCertificates = [ options.ClientCertificate ];
                    break;
                case ClientCertSelectionType.Callback:
                    sslOptions.LocalCertificateSelectionCallback = delegate { return options.ClientCertificate; };
                    break;
#if NET8_0_OR_GREATER
                case ClientCertSelectionType.CertContext:
                    sslOptions.ClientCertificateContext = SslStreamCertificateContext.Create(options.ClientCertificate, []);
                    break;
#endif
                default:
                    throw new InvalidOperationException($"Certificate selection type {options.CertificateSelection} is not supported in this .NET version.");
            }
        }

        return sslOptions;
    }
}
