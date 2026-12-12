using System.ComponentModel.DataAnnotations;
using Aspire.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Amiasea.Aspire.Workflow.Contract;
using Amiasea.Aspire.Workflow;

namespace Amiasea.Aspire.Workflow;

public static class AmiaseaWorkflowsExtensions
{
    public static IDistributedApplicationBuilder AddAmiaseaWorkflows(
        this IDistributedApplicationBuilder builder)
    {
        // Normal DI registrations – the whole point of Option 1
        builder.Services
            .AddOptionsWithValidateOnStart<CapabilityCatalogOptions>()
            .BindConfiguration(CapabilityCatalogOptions.SectionName)
            .ValidateDataAnnotations();

        builder.Services.AddSingleton<CapabilityCatalog>();

        builder.AddParameter("nuget-config-path");

        builder.Services.AddSingleton(sp =>
        {
            var path = sp.GetRequiredService<IConfiguration>()["Parameters:nuget-config-path"]
                ?? throw new InvalidOperationException("Parameter 'nuget-config-path' is required.");
            return new NuGetConfigPath(path);
        });

        var engine = new WorkflowEngine(builder);

        engine.AddWorkflow<SchemaGenWorkflow, SchemaGenWorkflowOptions>(opts =>
        {
            opts.Name = "schema-gen";
            opts.DisplayName = "GraphQL Schema Generation";
        });

        engine.AddKeyedWorkflow<DataWorkflow, DataWorkflowOptions>("data", opts =>
        {
            opts.Name = "data";
            opts.DisplayName = "Data Infrastructure";
            opts.IsInteractive = true;
            opts.AutoStart = true;
        });

        engine.AddWorkflow<ApplicationWorkflow, ApplicationWorkflowOptions>(opts =>
        {
            opts.Name = "application";
            opts.DisplayName = "Application (API - UI)";
            opts.IsInteractive = true;
        })
        .WaitForWorkflow<DataWorkflow>("data")
        .WaitForWorkflow<SchemaGenWorkflow>();

        engine.Initialize(builder.Services);

        return builder;
    }
}
