using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Amiasea.Aspire.Contract;
using Microsoft.Extensions.DependencyInjection;

namespace Amiasea.Aspire.Workflows;

public sealed record UiTestOptions(
    string ImageTag = "latest");

public sealed class UiTestWorkflow(
    [FromKeyedServices("data")] DataWorkflow dataWorkflow,
    SchemaGenWorkflow schemaGen) : WorkflowResource
{
    private readonly string _instanceId = Guid.NewGuid().ToString("N");

    private IResourceBuilder<ContainerResource> _api = null!;
    private IResourceBuilder<ContainerResource> _ui = null!;
    private bool _isolationLevelReadUncommitted;

    private UiTestOptions Settings => Options.Get<UiTestOptions>() ?? new UiTestOptions();

    protected override void RegisterCommands()
    {
        RegisterStartCommand(
            displayName: "Start UI Test",
            customHandler: async context =>
            {
                var value = context.Arguments.GetString("isolation-level-read-uncommitted");
                _isolationLevelReadUncommitted = bool.TryParse(value, out var enabled) && enabled;

                await StartAsync(context.CancellationToken);

                var (uiUrl, connectionString) = await GetOutputsAsync(context.CancellationToken);

                return CommandResults.Success(
                    message: "UI test workflow is ready.",
                    result: JsonSerializer.Serialize(new
                    {
                        Ui = uiUrl,
                        ConnectionString = connectionString,
                        DistributedFiles = schemaGen.GetDistributedSchemaFiles()
                    }),
                    resultFormat: CommandResultFormat.Json);
            },
            commandOptions: new CommandOptions
            {
                UpdateState = context => CanStart(context.ResourceSnapshot.State?.Text)
                    ? ResourceCommandState.Enabled
                    : ResourceCommandState.Hidden,
                Arguments =
                [
                    new InteractionInput
                    {
                        Name = "isolation-level-read-uncommitted",
                        Label = "Read uncommitted isolation",
                        InputType = InputType.Boolean,
                        Value = "false"
                    }
                ]
            });

        RegisterStopCommand(displayName: "Stop UI Test");
    }

    public override void Configure()
    {
        var nugetConfigPath = GetContext<NuGetConfigPath>();

        // API
        _api = Builder
            .AddContainer($"api-{_instanceId}", "amiasea/aspnetcore-host-api", Settings.ImageTag)
            .WithImageRegistry("ghcr.io")
            .WithImagePullPolicy(ImagePullPolicy.Always)
            .WithResourceTypeDisplayName("API")
            .WithNuGetConfig(nugetConfigPath.Value)
            .WithBindMount(Catalog.CapabilitiesHostRoot, "/external")
            .WithReference(dataWorkflow.Database)
            .WithEnvironment(context =>
            {
                context.EnvironmentVariables["ASPNETCORE_ENVIRONMENT"] = "Development";
                context.EnvironmentVariables["Configuration"] = "Debug";
                context.EnvironmentVariables["CapabilityProjects"] = Catalog.ApiReferenceList;
                context.EnvironmentVariables["ASPNETCORE_URLS"] = "http://+:8080";
                context.EnvironmentVariables["DataCore__ConnectionString"] = dataWorkflow.Database;
                context.EnvironmentVariables["DataCore__IsolationLevelReadUncommitted"] =
                    _isolationLevelReadUncommitted.ToString();
            })
            .WithLifetime(ContainerLifetime.Session)
            .WithExplicitStart()
            .WithParentRelationship(this)
            .WithHttpEndpoint(
                port: null,
                targetPort: 8080,
                name: "graphql")
            .WithHttpHealthCheck("/graphql?query={__typename}", endpointName: "graphql")
            .WithUrlForEndpoint(
                "graphql",
                url =>
                {
                    url.Url = "/graphql";
                    url.DisplayText = "Nitro GraphQL";
                });

        var graphqlEndpoint = _api.GetEndpoint("graphql");

        // UI
        _ui = Builder
            .AddContainer($"ui-{_instanceId}", "amiasea/blazor-host-ui", Settings.ImageTag)
            .WithImageRegistry("ghcr.io")
            .WithImagePullPolicy(ImagePullPolicy.Always)
            .WithResourceTypeDisplayName("UI")
            .WithNuGetConfig(nugetConfigPath.Value)
            .WithBindMount(Catalog.CapabilitiesHostRoot, "/external")
            .WithEnvironment(context =>
            {
                context.EnvironmentVariables["ASPNETCORE_ENVIRONMENT"] = "Development";
                context.EnvironmentVariables["Configuration"] = "Debug";
                context.EnvironmentVariables["CapabilityProjects"] = Catalog.UiReferenceList;
                context.EnvironmentVariables["ASPNETCORE_URLS"] = "http://+:8080";
            })
            .WithEnvironment("Api__GraphQlEndpoint", ReferenceExpression.Create($"{graphqlEndpoint}/graphql"))
            .WithLifetime(ContainerLifetime.Session)
            .WithExplicitStart()
            .WithParentRelationship(this)
            .WithHttpEndpoint(
                port: null,
                targetPort: 8080,
                name: "http")
            .WithHttpHealthCheck("/", endpointName: "http")
            .WithUrlForEndpoint(
                "http",
                url =>
                {
                    url.DisplayText = "Blazor UI";
                });
    }

    protected override async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        var commands = Services.GetRequiredService<ResourceCommandService>();
        var notifications = Services.GetRequiredService<ResourceNotificationService>();

        // 1. Start API
        var apiResult = await commands.ExecuteCommandAsync(
            _api.Resource,
            KnownResourceCommands.StartCommand,
            cancellationToken: cancellationToken);

        if (!apiResult.Success)
        {
            throw new InvalidOperationException(
                apiResult.Message ?? "Failed to start API.");
        }

        await notifications.WaitForResourceHealthyAsync(
            _api.Resource.Name,
            cancellationToken);

        // 2. Start UI
        var uiResult = await commands.ExecuteCommandAsync(
            _ui.Resource,
            KnownResourceCommands.StartCommand,
            cancellationToken: cancellationToken);

        if (!uiResult.Success)
        {
            throw new InvalidOperationException(
                uiResult.Message ?? "Failed to start UI.");
        }

        await notifications.WaitForResourceHealthyAsync(
            _ui.Resource.Name,
            cancellationToken);
    }

    protected override async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        var commands = Services.GetRequiredService<ResourceCommandService>();
        var notifications = Services.GetRequiredService<ResourceNotificationService>();

        // 1. Stop UI first
        var uiResult = await commands.ExecuteCommandAsync(
            _ui.Resource,
            KnownResourceCommands.StopCommand,
            cancellationToken: cancellationToken);

        if (uiResult.Success)
        {
            await notifications.WaitForResourceAsync(
                _ui.Resource.Name,
                e => e.Snapshot.State?.Text is null ||
                     e.Snapshot.State.Text == KnownResourceStates.NotStarted ||
                     KnownResourceStates.TerminalStates.Contains(e.Snapshot.State.Text),
                cancellationToken);
        }

        // 2. Stop API (DataWorkflow SQL Server and SchemaGen remain shared)
        var apiResult = await commands.ExecuteCommandAsync(
            _api.Resource,
            KnownResourceCommands.StopCommand,
            cancellationToken: cancellationToken);

        if (apiResult.Success)
        {
            await notifications.WaitForResourceAsync(
                _api.Resource.Name,
                e => e.Snapshot.State?.Text is null ||
                     e.Snapshot.State.Text == KnownResourceStates.NotStarted ||
                     KnownResourceStates.TerminalStates.Contains(e.Snapshot.State.Text),
                cancellationToken);
        }
    }

    public async Task<(string UiUrl, string ConnectionString)> GetOutputsAsync(
        CancellationToken cancellationToken = default)
    {
        var uiEndpoint = await _ui.GetEndpoint("http")
            .GetValueAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(uiEndpoint))
        {
            throw new InvalidOperationException("The UI HTTP endpoint was not allocated.");
        }

        var connectionString = await dataWorkflow.GetConnectionStringAsync(cancellationToken);

        return (uiEndpoint.TrimEnd('/'), connectionString);
    }
}
