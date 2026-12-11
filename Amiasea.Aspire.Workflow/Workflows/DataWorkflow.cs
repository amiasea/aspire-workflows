using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Amiasea.Aspire.Workflow.Contract;
using Microsoft.Extensions.DependencyInjection;
using JasperFx.Core;

namespace Amiasea.Aspire.Workflow;


public sealed class DataWorkflowOptions : WorkflowOptions
{
  public string ImageTag { get; set; } = "latest";
}

public sealed class DataWorkflow : WorkflowResource<DataWorkflowOptions>
{
  private IResourceBuilder<AzureSqlServerResource> Sql { get; set; } = null!;
  private IResourceBuilder<ContainerResource> Migration { get; set; } = null!;

  public IResourceBuilder<AzureSqlDatabaseResource> Database { get; private set; } = null!;

  protected override void RegisterCommands()
  {
    RegisterStartCommand(
        displayName: "Start Data Infrastructure",
        customHandler: async context =>
        {
          await StartAsync(context.CancellationToken);

          var connectionString = await GetConnectionStringAsync(context.CancellationToken);

          return CommandResults.Success(
                  message: "Data infrastructure is ready.",
                  result: JsonSerializer.Serialize(new
                {
                  ConnectionString = connectionString
                }),
                  resultFormat: CommandResultFormat.Json);
        });

    RegisterStopCommand(displayName: "Stop Data Infrastructure");
  }

  /// <summary>
  /// Structural registration only. No DI services or CapabilityCatalog allowed here.
  /// </summary>
  public override void Configure()
  {
    var sqlName = ServiceKey is null or "data"
        ? "sql"
        : $"sql-{ServiceKey.ToString()!.PascalToKebabCase()}";

    var dbName = ServiceKey is null or "data"
        ? "tannin"
        : $"tannin-{ServiceKey.ToString()!.PascalToKebabCase()}";

    Sql = Builder.AddAzureSqlServer(sqlName)
        .RunAsContainer(container =>
        {
          container
                  .WithImage("mssql/azure-sql-db-server", "latest")
                  .WithImageRegistry("mcr.microsoft.com")
                  .WithDataVolume()
                  .WithResourceTypeDisplayName("SQL Server")
                  .WithLifetime(ContainerLifetime.Session)
                  .WithParentRelationship(this)
                  .WithExplicitStart();
        });

    Database = Sql.AddDatabase(dbName);

    var containerName = ServiceKey is null
        ? "migrations"
        : $"migrations-{ServiceKey.ToString()!.PascalToKebabCase()}";

    // Declare the migration container. Catalog-dependent configuration
    // is applied later in ConfigureResources.
    Migration = Builder
        .AddContainer(containerName, "amiasea/ef-migrations", Options.ImageTag)
        .WithImageRegistry("ghcr.io")
        .WithImagePullPolicy(ImagePullPolicy.Always)
        .WithResourceTypeDisplayName("Database Migrations")
        .WithEnvironment("SQL_CONNECTION_STRING", Database)
        .WithLifetime(ContainerLifetime.Session)
        .WithParentRelationship(this)
        .WithExplicitStart()
        .WaitFor(Database);
  }

  /// <summary>
  /// Called by WorkflowEngine on BeforeStartEvent.
  /// Safe to resolve services and finish configuring the resource.
  /// </summary>
  protected override void ConfigureResources(IServiceProvider services)
  {
    var catalog = services.GetRequiredService<CapabilityCatalog>();
    var nugetConfig = services.GetRequiredService<NuGetConfigPath>();

    Migration = catalog.SourceKind switch
    {
      CapabilitySourceKind.SolutionFile => Migration
          .WithNuGetConfig(nugetConfig.Value)
          .WithEnvironment("MigrationProjects", catalog.MigrationReferenceList)
          .WithBindMount(catalog.CapabilitiesHostRoot, "/external"),

      CapabilitySourceKind.LockFile => Migration
          .WithNuGetConfig(nugetConfig.Value)
          .WithEnvironment("MigrationPackages", catalog.MigrationReferenceList),

      _ => throw new System.Diagnostics.UnreachableException(
          $"Unsupported source kind: {catalog.SourceKind}")
    };
  }

  public async Task<string> GetConnectionStringAsync(CancellationToken cancellationToken = default)
  {
    var connectionString = await Database.Resource
        .ConnectionStringExpression
        .GetValueAsync(cancellationToken);

    if (string.IsNullOrWhiteSpace(connectionString))
    {
      throw new InvalidOperationException("The database connection string is unavailable.");
    }

    return connectionString;
  }

  protected override async Task StartCoreAsync(CancellationToken cancellationToken)
  {
    var commands = Services.GetRequiredService<ResourceCommandService>();
    var notifications = Services.GetRequiredService<ResourceNotificationService>();

    // 1. Start SQL Server and wait until healthy.
    var sqlResult = await commands.ExecuteCommandAsync(
        Sql.Resource,
        KnownResourceCommands.StartCommand,
        cancellationToken: cancellationToken);

    if (!sqlResult.Success)
    {
      throw new InvalidOperationException(
          sqlResult.Message ?? "Failed to start SQL Server.");
    }

    await notifications.WaitForResourceHealthyAsync(
        Sql.Resource.Name,
        cancellationToken);

    // 2. Ensure the logical database resource is healthy/ready and has a valid connection string.
    await notifications.WaitForResourceHealthyAsync(
        Database.Resource.Name,
        cancellationToken);

    _ = await GetConnectionStringAsync(cancellationToken);

    // 3. Run database migrations and wait for completion.
    var migrationResult = await commands.ExecuteCommandAsync(
        Migration.Resource,
        KnownResourceCommands.StartCommand,
        cancellationToken: cancellationToken);

    if (!migrationResult.Success)
    {
      throw new InvalidOperationException(
          migrationResult.Message ?? "Failed to start database migrations.");
    }

    var migrationEvent = await notifications.WaitForResourceAsync(
        Migration.Resource.Name,
        e => KnownResourceStates.TerminalStates.Contains(e.Snapshot.State?.Text),
        cancellationToken);

    var finalState = migrationEvent.Snapshot.State?.Text;
    var exitCode = migrationEvent.Snapshot.ExitCode;

    if (finalState != KnownResourceStates.Finished &&
        !(finalState == KnownResourceStates.Exited && exitCode is null or 0))
    {
      throw new InvalidOperationException(
          $"Database migrations failed (state: '{finalState}', exit code: {exitCode}).");
    }
  }

  protected override async Task StopCoreAsync(CancellationToken cancellationToken)
  {
    var commands = Services.GetRequiredService<ResourceCommandService>();
    var notifications = Services.GetRequiredService<ResourceNotificationService>();

    await commands.ExecuteCommandAsync(
        Migration.Resource,
        KnownResourceCommands.StopCommand,
        cancellationToken: cancellationToken);

    var sqlResult = await commands.ExecuteCommandAsync(
        Sql.Resource,
        KnownResourceCommands.StopCommand,
        cancellationToken: cancellationToken);

    if (sqlResult.Success)
    {
      await notifications.WaitForResourceAsync(
          Sql.Resource.Name,
          e => e.Snapshot.State?.Text is null ||
               e.Snapshot.State.Text == KnownResourceStates.NotStarted ||
               KnownResourceStates.TerminalStates.Contains(e.Snapshot.State.Text),
          cancellationToken);
    }
  }
}