using Aspire.Hosting.Utils;
using EssentialCSharp.Web.Hosting;

var builder = DistributedApplication.CreateBuilder(args);

// The ProjectReference that generates this metadata also builds Web before EF's --no-build update.
var webProjectPath = new Projects.EssentialCSharp_Web().ProjectPath;

// Tests set this so each run starts from fresh, disposable databases instead of the developer's volumes.
bool ephemeralDatabases = bool.TryParse(builder.Configuration["EssentialCSharpWeb:EphemeralDatabases"], out bool ephemeral) && ephemeral;

// Opt-in: run the real production image (built from EssentialCSharp.Web/Dockerfile) configured like the
// Azure Container App, instead of the project in Development. The ProductionImage tests set this.
bool productionImage = bool.TryParse(builder.Configuration["EssentialCSharpWeb:ProductionImage"], out bool image) && image;

var sqlServer = builder.AddSqlServer("sqlserver");
var postgresServer = builder.AddPostgres("postgres")
    .WithImage("pgvector/pgvector", "pg17");
if (!ephemeralDatabases)
{
    sqlServer.WithDataVolume().WithLifetime(ContainerLifetime.Persistent);
    postgresServer.WithDataVolume().WithLifetime(ContainerLifetime.Persistent);
}

var sql = sqlServer.AddDatabase("EssentialCSharpWebContextConnection");
var postgres = postgresServer.AddDatabase("PostgresVectorStore");

if (productionImage)
{
    // Outside Development, Web sends email only through Mailjet and refuses a MailPit connection string, and
    // the Ollama wiring targets the project resource, so neither is attached here.
    string repositoryRoot = Path.GetDirectoryName(Path.GetDirectoryName(webProjectPath))
        ?? throw new InvalidOperationException($"Could not find the repository root above '{webProjectPath}'.");
    builder.AddEssentialCSharpWebContainerImage(
        repositoryRoot,
        sql,
        postgres,
        builder.Configuration["EssentialCSharpWeb:SourceRevision"] is { Length: > 0 } revision ? revision : "local");
}
else
{
    // Catches Identity email (confirmation, password reset) locally; Web switches to SMTP when it sees this reference.
    var mailpit = builder.AddMailPit("mailpit");
    if (!ephemeralDatabases)
    {
        // Unlike the database integrations, MailPit's WithDataVolume requires a name; generate the same style.
        mailpit.WithDataVolume(VolumeNameGenerator.Generate(mailpit, "data")).WithLifetime(ContainerLifetime.Persistent);
    }

    builder.AddEssentialCSharpWeb(webProjectPath, sql, postgres)
        .WithReference(mailpit)
        .WaitFor(mailpit)
        .WithEssentialCSharpLocalAI();
}

builder.Build().Run();
