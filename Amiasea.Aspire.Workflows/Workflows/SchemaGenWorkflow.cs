using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Amiasea.Aspire.Contract;
using Microsoft.Extensions.DependencyInjection;
using JasperFx.Core;

namespace Amiasea.Aspire.Workflows;

public sealed record SchemaGenOptions(
    string? StagingOutputDirectory = null,
    string ImageTag = "latest");

public sealed class SchemaGenWorkflow : WorkflowResource
{
    public IResourceBuilder<ContainerResource> SchemaGen { get; private set; } = null!;

    private SchemaGenOptions Settings => Options.Get<SchemaGenOptions>() ?? new SchemaGenOptions();

    private string FullStagingDir
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Settings.StagingOutputDirectory))
            {
                return Path.GetFullPath(Settings.StagingOutputDirectory);
            }

            var folderName = ServiceKey is null
                ? "amiasea-graphql-schemas"
                : $"amiasea-graphql-schemas-{ServiceKey.ToString()!.PascalToKebabCase()}";

            return Path.GetFullPath(Path.Combine(Path.GetTempPath(), folderName));
        }
    }

    protected override void RegisterCommands()
    {
        RegisterStartCommand(
            displayName: "Generate & Distribute GraphQL Schemas",
            customHandler: async context =>
            {
                await StartAsync(context.CancellationToken);
                var distributedPaths = GetDistributedSchemaFiles();

                return CommandResults.Success(
                    message: $"Generated and distributed {distributedPaths.Length} schema file(s).",
                    result: JsonSerializer.Serialize(new { DistributedFiles = distributedPaths }),
                    resultFormat: CommandResultFormat.Json);
            });

        RegisterStopCommand(displayName: "Stop GraphQL Schema Generation");
    }

    public override void Configure()
    {
        Directory.CreateDirectory(FullStagingDir);

        var nugetConfigPath = GetContext<NuGetConfigPath>();
        var containerName = ServiceKey is null
            ? "graphql-schema-gen"
            : $"graphql-schema-gen-{ServiceKey.ToString()!.PascalToKebabCase()}";

        SchemaGen = Builder
            .AddContainer(containerName, "amiasea/aspnetcore-graphql-schema-gen", Settings.ImageTag)
            .WithImageRegistry("ghcr.io")
            .WithImagePullPolicy(ImagePullPolicy.Always)
            .WithResourceTypeDisplayName("GraphQL Schema Generator")
            .WithEntrypoint("pwsh")
            .WithArgs("./Entrypoint.ps1", "/out")
            .WithNuGetConfig(nugetConfigPath.Value)
            .WithEnvironment(context =>
            {
                context.EnvironmentVariables["CapabilityProjects"] = Catalog.ApiReferenceList;
            })
            .WithBindMount(Catalog.CapabilitiesHostRoot, "/external")
            .WithBindMount(FullStagingDir, "/out")
            .WithLifetime(ContainerLifetime.Session)
            .WithParentRelationship(this)
            .WithExplicitStart();
    }

    protected override async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        // Clear stale schemas from previous runs before generating
        if (Directory.Exists(FullStagingDir))
        {
            foreach (var existing in Directory.GetFiles(FullStagingDir, "*.graphql"))
            {
                File.Delete(existing);
            }
        }

        var commands = Services.GetRequiredService<ResourceCommandService>();
        var notifications = Services.GetRequiredService<ResourceNotificationService>();

        var result = await commands.ExecuteCommandAsync(
            SchemaGen.Resource,
            KnownResourceCommands.StartCommand,
            cancellationToken: cancellationToken);

        if (!result.Success)
        {
            throw new InvalidOperationException(
                result.Message ?? "Failed to start GraphQL schema generation.");
        }

        var schemaEvent = await notifications.WaitForResourceAsync(
            SchemaGen.Resource.Name,
            e => KnownResourceStates.TerminalStates.Contains(e.Snapshot.State?.Text),
            cancellationToken);

        var finalState = schemaEvent.Snapshot.State?.Text;
        var exitCode = schemaEvent.Snapshot.ExitCode;

        if (finalState != KnownResourceStates.Finished &&
            !(finalState == KnownResourceStates.Exited && exitCode is null or 0))
        {
            throw new InvalidOperationException(
                $"GraphQL schema generation failed (state: '{finalState}', exit code: {exitCode}).");
        }

        DistributeSchemasToClientProjects(FullStagingDir);
    }

    protected override async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        var commands = Services.GetRequiredService<ResourceCommandService>();
        var notifications = Services.GetRequiredService<ResourceNotificationService>();

        var result = await commands.ExecuteCommandAsync(
            SchemaGen.Resource,
            KnownResourceCommands.StopCommand,
            cancellationToken: cancellationToken);

        if (result.Success)
        {
            await notifications.WaitForResourceAsync(
                SchemaGen.Resource.Name,
                e => e.Snapshot.State?.Text is null ||
                     e.Snapshot.State.Text == KnownResourceStates.NotStarted ||
                     KnownResourceStates.TerminalStates.Contains(e.Snapshot.State.Text),
                cancellationToken);
        }
    }

    private void DistributeSchemasToClientProjects(string fullStagingDir)
    {
        var generatedSchemas = Directory.GetFiles(fullStagingDir, "*.graphql", SearchOption.TopDirectoryOnly);
        if (generatedSchemas.Length == 0)
        {
            throw new InvalidOperationException(
                "GraphQL schema generation produced no .graphql files.");
        }

        var unmatchedSchemas = new HashSet<string>(generatedSchemas, StringComparer.OrdinalIgnoreCase);

        foreach (var (capabilityName, clientProjectDir) in Catalog.ClientProjectDirectoriesByCapability)
        {
            var matchingSchemas = generatedSchemas
                .Where(file =>
                {
                    var schemaName = Path.GetFileNameWithoutExtension(file);
                    return schemaName.Equals(capabilityName, StringComparison.OrdinalIgnoreCase)
                        || schemaName.StartsWith($"{capabilityName}.", StringComparison.OrdinalIgnoreCase);
                })
                .ToArray();

            if (matchingSchemas.Length == 0)
            {
                throw new InvalidOperationException(
                    $"Convention violation: No generated GraphQL schema matched capability '{capabilityName}'. " +
                    $"Expected '{capabilityName}.graphql' or '{capabilityName}.*.graphql'.");
            }

            var targetSchemasDir = Path.Combine(clientProjectDir, "Schemas");
            Directory.CreateDirectory(targetSchemasDir);

            foreach (var sourceFile in matchingSchemas)
            {
                var destinationFile = Path.Combine(targetSchemasDir, Path.GetFileName(sourceFile));
                File.Copy(sourceFile, destinationFile, overwrite: true);
                unmatchedSchemas.Remove(sourceFile);
            }
        }

        if (unmatchedSchemas.Count > 0)
        {
            var orphanNames = string.Join(", ", unmatchedSchemas.Select(Path.GetFileName));
            throw new InvalidOperationException(
                $"Convention violation: Generated schema(s) [{orphanNames}] did not match any capability client project in the catalog.");
        }
    }

    public string[] GetDistributedSchemaFiles() =>
        Catalog.ClientProjectDirectoriesByCapability.Values
            .Select(dir => Path.Combine(dir, "Schemas"))
            .Where(Directory.Exists)
            .SelectMany(dir => Directory.GetFiles(dir, "*.graphql", SearchOption.TopDirectoryOnly))
            .ToArray();
}
