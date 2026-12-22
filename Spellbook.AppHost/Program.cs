var builder = DistributedApplication.CreateBuilder(args);

var staticRoot = Path.GetFullPath(
    Path.Combine(builder.AppHostDirectory, "..", "publish", "wwwroot"));

builder.AddProject<Projects.Spellbook_DevHost>("spellbook")
    .WithHttpEndpoint()
    .WithOtlpExporter(Aspire.Hosting.OtlpProtocol.HttpProtobuf)
    .WithEnvironment("SPELLBOOK_STATIC_ROOT", staticRoot);

builder.Build().Run();
