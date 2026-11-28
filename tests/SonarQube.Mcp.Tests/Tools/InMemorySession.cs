using System.IO.Pipelines;

using Microsoft.Extensions.DependencyInjection;

using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using SonarQube.Mcp.Configuration;

namespace SonarQube.Mcp.Tests.Tools;

/// <summary>
/// The production server (<see cref="McpServerSetup.AddServer"/>) and a real <see cref="McpClient"/>,
/// connected by two in-memory pipes: the protocol-level tests' only way in, so that what they
/// exercise is the registration the binary ships rather than a copy of it.
/// </summary>
internal sealed class InMemorySession : IAsyncDisposable
{
    private readonly Pipe _toServer;
    private readonly Pipe _toClient;
    private readonly ServiceProvider _provider;
    private readonly CancellationTokenSource _stop;
    private readonly Task _server;

    private InMemorySession(Pipe toServer, Pipe toClient, ServiceProvider provider, CancellationTokenSource stop, Task server, McpClient client)
    {
        _toServer = toServer;
        _toClient = toClient;
        _provider = provider;
        _stop = stop;
        _server = server;
        Client = client;
    }

    internal McpClient Client { get; }

    /// <summary>Starts the server and connects a client to it.</summary>
    /// <param name="options">The server's configuration.</param>
    /// <param name="cancellationToken">Cancels the connection.</param>
    /// <param name="clientOptions">The client's options, such as the protocol revision it asks for.</param>
    internal static async Task<InMemorySession> StartAsync(
        SonarQubeMcpOptions options,
        CancellationToken cancellationToken,
        McpClientOptions? clientOptions = null)
    {
        var toServer = new Pipe();
        var toClient = new Pipe();

        var services = new ServiceCollection();
        McpServerSetup.AddServer(services, options)
            .WithStreamServerTransport(toServer.Reader.AsStream(), toClient.Writer.AsStream());

        var provider = services.BuildServiceProvider();
        var stop = new CancellationTokenSource();
        var server = provider.GetRequiredService<McpServer>().RunAsync(stop.Token);

        var client = await McpClient.CreateAsync(
            new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream()),
            clientOptions,
            cancellationToken: cancellationToken);

        return new InMemorySession(toServer, toClient, provider, stop, server, client);
    }

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        await _stop.CancelAsync();

        try
        {
            await _server;
        }
        catch (OperationCanceledException)
        {
            // The cancellation above is how the server is stopped.
        }

        await _toServer.Writer.CompleteAsync();
        await _toClient.Writer.CompleteAsync();
        await _provider.DisposeAsync();
        _stop.Dispose();
    }
}
