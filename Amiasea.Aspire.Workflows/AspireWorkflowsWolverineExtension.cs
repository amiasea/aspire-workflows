using System.ComponentModel.DataAnnotations;
using Aspire.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Wolverine;
using Amiasea.Aspire.Contract;
using Amiasea.Aspire.Workflows;

namespace Amiasea.Aspire.Workflows;

public sealed class AspireWorkflowsWolverineExtension(
    IDistributedApplicationBuilder builder) : IWolverineExtension
{
  public void Configure(WolverineOptions options)
  {
    builder.Services
      .AddOptionsWithValidateOnStart<CapabilityCatalogOptions>()
      .BindConfiguration(CapabilityCatalogOptions.SectionName)
      .ValidateDataAnnotations();

    var capabilityCatalogOptions = builder.Configuration
      .GetSection(CapabilityCatalogOptions.SectionName)
      .Get<CapabilityCatalogOptions>()
      ?? throw new InvalidOperationException(
        $"Configuration section '{CapabilityCatalogOptions.SectionName}' is required.");
    Validator.ValidateObject(
      capabilityCatalogOptions,
      new ValidationContext(capabilityCatalogOptions),
      validateAllProperties: true);

    var capabilityCatalog = new CapabilityCatalog(Options.Create(capabilityCatalogOptions));

    builder.AddParameter("nuget-config-path");

    var nugetConfigPath = builder.Configuration["Parameters:nuget-config-path"]
        ?? throw new InvalidOperationException(
            "Parameter 'Parameters:nuget-config-path' must be configured.");

    var workflowEngine = new WorkflowEngine(builder)
        .RegisterContext(capabilityCatalog)
        .RegisterContext(new NuGetConfigPath(nugetConfigPath));

    workflowEngine.AddWorkflow<SchemaGenWorkflow>(opts =>
    {
      opts.Name = "schema-gen";
      opts.DisplayName = "GraphQL Schema Generation";
    });

    workflowEngine.AddKeyedWorkflow<DataWorkflow>("data", opts =>
    {
      opts.Name = "data";
      opts.DisplayName = "Data Infrastructure";
      opts.IsInteractive = true;
      opts.AutoStart = true;
    });

    workflowEngine.AddWorkflow<UiTestWorkflow>(opts =>
    {
      opts.Name = "ui-test";
      opts.DisplayName = "UI - Test";
      opts.IsInteractive = true;
    })
    .WaitForWorkflow<DataWorkflow>("data")
    .WaitForWorkflow<SchemaGenWorkflow>();

    workflowEngine.Initialize(options.Services);
  }
}
