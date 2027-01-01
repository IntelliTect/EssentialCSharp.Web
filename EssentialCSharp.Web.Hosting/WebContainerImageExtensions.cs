using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

namespace EssentialCSharp.Web.Hosting;

/// <summary>
/// Runs Web from its production Dockerfile, configured like the Azure Container App, so tests catch problems
/// only the deployed container has (image build, chiseled base image, non-Development config, forwarded
/// headers, port 8080, the EF migration bundle). Local test infrastructure only: never a deployment path.
/// </summary>
public static class WebContainerImageExtensions
{
    public const string WebResourceName = "essentialcsharp-web";
    public const string MigrationsResourceName = "essentialcsharp-web-migrations";
    public const string ImageName = "essentialcsharp-web-production-image";
    public const string ImageTag = "local";

    /// <summary>The port the image listens on (the base image's ASPNETCORE_HTTP_PORTS) and the Container App targets.</summary>
    public const int ContainerPort = 8080;

    /// <summary>
    /// Deployed environments set this; Staging is what dev.essentialcsharp.com runs. Production refuses the
    /// test-only opt-outs below (hCaptcha test keys, Data Protection keys without Key Vault).
    /// </summary>
    public const string EnvironmentName = "Staging";

    /// <summary>
    /// Builds the image once, runs its <c>/app/efbundle</c> as a one-shot container (as the deploy's migration
    /// job does), then starts Web from the same image.
    /// </summary>
    /// <param name="builder">The executing AppHost.</param>
    /// <param name="repositoryRoot">The Web repository root, which is the Dockerfile's build context.</param>
    /// <param name="webDatabase">The SQL database connection resource.</param>
    /// <param name="vectorDatabase">The PostgreSQL database connection resource.</param>
    /// <param name="sourceRevision">Stamped into the image and reported by <c>GET /version</c>.</param>
    /// <returns>The Web container, whose <c>http</c> endpoint targets <see cref="ContainerPort"/>.</returns>
    public static IResourceBuilder<ContainerResource> AddEssentialCSharpWebContainerImage(
        this IDistributedApplicationBuilder builder,
        string repositoryRoot,
        IResourceBuilder<IResourceWithConnectionString> webDatabase,
        IResourceBuilder<IResourceWithConnectionString> vectorDatabase,
        string sourceRevision)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);
        ArgumentNullException.ThrowIfNull(webDatabase);
        ArgumentNullException.ThrowIfNull(vectorDatabase);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceRevision);
        const string dockerfile = "EssentialCSharp.Web/Dockerfile";
        if (!Path.IsPathFullyQualified(repositoryRoot) || !File.Exists(Path.Combine(repositoryRoot, dockerfile)))
        {
            throw new ArgumentException(
                $"'{repositoryRoot}' is not an absolute path to the Web repository root (no {dockerfile} there).",
                nameof(repositoryRoot));
        }

        // The migration resource builds the image; Web runs the tag it produced and starts only after the
        // bundle exited successfully, so the tag is always this run's build.
        var migrations = builder.AddDockerfile(MigrationsResourceName, repositoryRoot, dockerfile)
            .WithImage(ImageName, ImageTag)
            // Public packages and placeholder content only: no private feed secret is needed.
            .WithBuildArg("ACCESS_TO_NUGET_FEED", "false")
            .WithBuildArg("SOURCE_REVISION", sourceRevision)
            .WithEntrypoint("/app/efbundle")
            .WaitFor(webDatabase);
        // The bundle starts the app's host to find the DbContext, so it needs the same settings as Web.
        ConfigureLikeContainerApp(migrations, webDatabase, vectorDatabase);

        var web = builder.AddContainer(WebResourceName, ImageName, ImageTag)
            .WithImagePullPolicy(ImagePullPolicy.Never)
            .WithHttpEndpoint(targetPort: ContainerPort, name: "http")
            .WaitFor(vectorDatabase)
            .WaitForCompletion(migrations);
        ConfigureLikeContainerApp(web, webDatabase, vectorDatabase);
        web.WithEnvironment("SiteSettings__BaseUrl", web.GetEndpoint("http"));
        // The Container App's memory limit (container_apps.tf: memory = "0.5Gi").
        web.WithContainerRuntimeArgs("--memory=512m");
        return web;
    }

    // Same variable names as the Container App (Terraform env/shared/locals.tf web_plain_env_vars and
    // web_secret_env_vars), with test values. Callers override the AI and hCaptcha endpoints.
    private static void ConfigureLikeContainerApp(
        IResourceBuilder<ContainerResource> container,
        IResourceBuilder<IResourceWithConnectionString> webDatabase,
        IResourceBuilder<IResourceWithConnectionString> vectorDatabase)
    {
        container
            .WithReference(webDatabase, connectionName: "EssentialCSharpWebContextConnection")
            .WithReference(vectorDatabase, connectionName: "PostgresVectorStore")
            .WithEnvironment("ASPNETCORE_ENVIRONMENT", EnvironmentName)
            .WithEnvironment("ASPNETCORE_FORWARDEDHEADERS_ENABLED", "true")
            .WithEnvironment("TryDotNet__Origin", "https://try.essentialcsharp.test")
            // No Azure OpenAI endpoint: Foundry and managed identity can't run locally (see the PR notes).
            .WithEnvironment("AIOptions__Endpoint", "")
            .WithEnvironment("AIOptions__ChatDeploymentName", "web-chat")
            .WithEnvironment("AIOptions__VectorGenerationDeploymentName", "embedding-model")
            // Replaces DataProtection__AzureKeyVaultKeyUri: keys persist to SQL as in Azure, unencrypted.
            .WithEnvironment("DataProtection__AllowUnprotectedKeys", "true")
            .WithEnvironment("Authentication__github__clientId", "prod-image-test-github-client")
            .WithEnvironment("Authentication__github__clientSecret", "prod-image-test-github-secret")
            .WithEnvironment("Authentication__microsoft__clientId", "prod-image-test-microsoft-client")
            .WithEnvironment("Authentication__microsoft__clientSecret", "prod-image-test-microsoft-secret")
            // Mailjet is the only sender outside Development; tests never trigger a send.
            .WithEnvironment("AuthMessageSender__ApiKey", "prod-image-test-mailjet-key")
            .WithEnvironment("AuthMessageSender__SecretKey", "prod-image-test-mailjet-secret")
            .WithEnvironment("AuthMessageSender__SendFromEmail", "no-reply@essentialcsharp.test")
            .WithEnvironment("AuthMessageSender__SendFromName", "Essential C# (production image test)")
            // hCaptcha's published test keys, which Staging accepts only with AllowTestKeys.
            .WithEnvironment("HCaptcha__SecretKey", "0x0000000000000000000000000000000000000000")
            .WithEnvironment("HCaptcha__SiteKey", "10000000-ffff-ffff-ffff-000000000001")
            .WithEnvironment("HCaptcha__AllowTestKeys", "true")
            // Without Aspire's container tunnel, host resources' endpoints resolve to host.docker.internal inside
            // containers; Docker Desktop and Podman define it, Docker Engine on Linux needs this mapping.
            .WithContainerRuntimeArgs("--add-host=host.docker.internal:host-gateway");
    }
}
