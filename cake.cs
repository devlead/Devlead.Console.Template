#!/usr/bin/env dotnet
#:sdk Cake.Sdk@7.0.0
#:property IncludeAdditionalFiles=./build/*.cs

/*****************************
 * Setup
 *****************************/
Setup(
    static context => {
        InstallTool("dotnet:https://api.nuget.org/v3/index.json?package=GitVersion.Tool&version=7.0.1");
        InstallTool("dotnet:https://api.nuget.org/v3/index.json?package=DPI&version=2026.12.9.594");

        var assertedVersions = context.GitVersion(new GitVersionSettings
            {
                OutputType = GitVersionOutput.Json,
                MinToolVersion = 7
            });

        var buildDate = DateTime.UtcNow;
        var runNumber = GitHubActions.IsRunningOnGitHubActions
                            ? GitHubActions.Environment.Workflow.RunNumber
                            : (short)((buildDate - buildDate.Date).TotalSeconds/3);
        var version = FormattableString
                        .Invariant($"{buildDate:yyyy.M.d}.{runNumber}");

        var branchName = assertedVersions.BranchName;
        var isMainBranch = StringComparer.OrdinalIgnoreCase.Equals("main", branchName);
        var isDevelopmentBranch = StringComparer.OrdinalIgnoreCase.Equals("development", branchName);

        context.Information("Building version {0} (Branch: {1}, IsMain: {2}, IsDevelopment: {3})",
            version,
            branchName,
            isMainBranch,
            isDevelopmentBranch);

        var artifactsPath = context
                            .MakeAbsolute(context.Directory("./artifacts"));

        return new BuildData(
            version,
            isMainBranch,
            isDevelopmentBranch,
            GitHubActions.IsRunningOnGitHubActions,
            GitHubActions.IsRunningOnGitHubActions ? GitHubActions.Environment.Workflow.Ref : null,
            "src",
            "src/Devlead.Console.Template/Devlead.Console.Template.csproj",
            artifactsPath,
            artifactsPath.Combine(version),
            (data, msbuildsetting) => new DotNetMSBuildSettings
                                                                {
                                                                    ArgumentCustomization = args => args
                                                                                                        .Append("/property:TargetFrameworks=\\\"net10.0;net11.0\\\"")
                                                                                                        .Append(msbuildsetting.Targets.Contains("Pack") ? string.Empty : "-restore"),
                                                                }
                                                                    .SetConfiguration("Release")
                                                                    .SetVersion(data.Version)
                                                                    .WithProperty("Copyright", $"Mattias Karlsson © {DateTime.UtcNow.Year}")
                                                                    .WithProperty("Authors", "devlead")
                                                                    .WithProperty("Company", "devlead")
                                                                    .WithProperty("PackageLicenseExpression", "MIT")
                                                                    .WithProperty("PackageTags", "Console;Template")
                                                                    .WithProperty("PackageDescription", "Mattias Karlsson's optinionated alternative to dotnet new console")
                                                                    .WithProperty("PackageIconUrl", "https://cdn.jsdelivr.net/gh/devlead/Devlead.Console.Template/src/devlead.png")
                                                                    .WithProperty("PackageIcon", "devlead.png")
                                                                    .WithProperty("PackageProjectUrl", "https://github.com/devlead/Devlead.Console.Template")
                                                                    .WithProperty("RepositoryUrl", "https://github.com/devlead/Devlead.Console.Template.git")
                                                                    .WithProperty("RepositoryType", "git")
                                                                    .WithProperty("ContinuousIntegrationBuild", GitHubActions.IsRunningOnGitHubActions ? "true" : "false")
                                                                    .WithProperty("EmbedUntrackedSources", "true")
                                                                    .WithProperty("PackageOutputPath", data.NuGetOutputPath.FullPath)
                                                                    .WithProperty("BaseOutputPath", data.BinaryOutputPath.FullPath + "/")
            );
    }
);

/*****************************
 * Tasks
 *****************************/
Task("NuGet-Login")
    .WithCriteria<BuildData>(static (_, data) => data.ShouldLoginNuGet())
    .Does<BuildData>(static async (context, data) =>
    {
        ArgumentException.ThrowIfNullOrEmpty(data.NuGetApiUser);

        context.Information("Logging in to NuGet...");
        data.NuGetApiKey = await GitHubActions.Commands.NuGetLogin(data.NuGetApiUser);
        ArgumentException.ThrowIfNullOrEmpty(data.NuGetApiKey);
    })
.Then("Clean")
    .Does<BuildData>(
        static (context, data) => context.CleanDirectories(data.DirectoryPathsToClean)
    )
.Then("Restore")
    .Does<BuildData>(
        static (context, data) => context.DotNetRestore(
            data.ProjectRoot.FullPath,
            new DotNetRestoreSettings {
                MSBuildSettings = data.MSBuildSettings
            }
        )
    )
.Then("Build")
    .Does<BuildData>(
        static (context, data) => context.DotNetBuild(
            data.ProjectRoot.FullPath,
            new DotNetBuildSettings {
                NoRestore = true,
                MSBuildSettings = data.MSBuildSettings
            }
        )
    )
.Then("Test")
    .Does<BuildData>(
        static (context, data) => context.DotNetTest(
            data.ProjectRoot.FullPath,
            new DotNetTestSettings {
                NoBuild = true,
                NoRestore = true,
                MSBuildSettings = data.MSBuildSettings
            }
        )
    )
.Then("Integration-Tests")
    .Default()
    .DoesForEach<BuildData, FilePath>(
        static (data, context)
            => context.GetFiles(data.BinaryOutputPath.FullPath + "/**/devleadconsole.dll").ToArray()
                is { Length: > 0 } files
                    ? files
                    : throw new CakeException("No integration tests found"),
        static (data, item, context)
            => context.DotNetTool(
                item.FullPath,
                new DotNetToolSettings {
                    ArgumentCustomization = args => {
                        context.Information("Testing {0}...", item);
                        
                        return args 
                                .Append("console")
                                .Append("mandatory")
                                .Append("--command-option-flag")
                                .AppendSwitchQuoted("--command-option-value", "=", data.Version);
                    },
                    HandleExitCode = exitCode => {
                        if (exitCode == 0)
                        {
                            context.Information("Successfully tested {0}", item);
                            return true;
                        }

                        throw new CakeException($"Failed testing {item} ({exitCode})");
                    }
                }
            )
    )
    .DeferOnError()
.Then("DPI")
    .Does<BuildData>(
        static async (context, data) => {
            var workload = data.ShouldReportDPI() && data.ShouldPrepareAzureWorkloadIdentity()
                            ? await GitHubActions.Commands.AzurePrepareWorkloadIdentity(data.AzureTenantId!, data.AzureClientId!)
                            : null;

            Command(
                new CommandSettings {
                    ToolName = "dpi",
                    ToolExecutableNames = ["dpi", "dpi.exe"],
                    EnvironmentVariables = workload is null
                        ? new Dictionary<string, string>()
                        : new Dictionary<string, string> {
                            ["AZURE_TENANT_ID"] = workload.TenantId,
                            ["AZURE_CLIENT_ID"] = workload.ClientId,
                            ["AZURE_FEDERATED_TOKEN_FILE"] = workload.FederatedTokenFile.FullPath
                        }
                },
                new ProcessArgumentBuilder()
                    .Append("nuget")
                    .Append("--silent")
                    .AppendSwitchQuoted("--output", "table")
                    .Append(
                        data.ShouldReportDPI()
                            ? "report"
                            : "analyze"
                        )
                    .AppendSwitchQuoted("--buildversion", data.Version)
            );
        }
    )
.Then("Pack")
    .Does<BuildData>(
        static (context, data) => context.DotNetPack(
            data.TemplateProject.FullPath,
            new DotNetPackSettings {
                NoBuild = true,
                NoRestore = true,
                OutputDirectory = data.NuGetOutputPath,
                ArgumentCustomization = args => args.Append("/m:1"),
                MSBuildSettings = data.MSBuildSettingsCustomization(
                    data,
                    new DotNetMSBuildSettings())
            }
        )
    )
.Then("Upload-Artifacts")
    .WithCriteria(BuildSystem.IsRunningOnGitHubActions, nameof(BuildSystem.IsRunningOnGitHubActions))
    .Does<BuildData>(
        static (context, data) => GitHubActions
                                    .Commands
                                    .UploadArtifact(data.ArtifactsPath, "artifacts")
    )
.Then("Push-GitHub-Packages")
    .WithCriteria<BuildData>( (context, data) => data.ShouldPushGitHubPackages())
    .DoesForEach<BuildData, FilePath>(
        static (data, context)
            => context.GetFiles(data.NuGetOutputPath.FullPath + "/*.nupkg"),
        static (data, item, context)
            => context.DotNetNuGetPush(
                item.FullPath,
            new DotNetNuGetPushSettings
            {
                Source = data.GitHubNuGetSource,
                ApiKey = data.GitHubNuGetApiKey
            }
        )
    )
.Then("Push-NuGet-Packages")
    .WithCriteria<BuildData>( (context, data) => data.ShouldPushNuGetPackages())
    .DoesForEach<BuildData, FilePath>(
        static (data, context)
            => context.GetFiles(data.NuGetOutputPath.FullPath + "/*.nupkg"),
        static (data, item, context)
            => context.DotNetNuGetPush(
                item.FullPath,
                new DotNetNuGetPushSettings
                {
                    Source = data.NuGetSource,
                    ApiKey = data.NuGetApiKey
                }
        )
    )
.Then("Create-GitHub-Release")
    .WithCriteria<BuildData>( (context, data) => data.ShouldPushNuGetPackages())
    .Does<BuildData>(
        static (context, data) => context
            .Command(
                new CommandSettings {
                    ToolName = "GitHub CLI",
                    ToolExecutableNames = new []{ "gh.exe", "gh" },
                    EnvironmentVariables = { { "GH_TOKEN", data.GitHubNuGetApiKey } }
                },
                new ProcessArgumentBuilder()
                    .Append("release")
                    .Append("create")
                    .Append(data.Version)
                    .AppendSwitchQuoted("--title", data.Version)
                    .Append("--generate-notes")
                    .Append(string.Join(
                        ' ',
                        context
                            .GetFiles(data.NuGetOutputPath.FullPath + "/*.nupkg")
                            .Select(path => path.FullPath.Quote())
                        ))

            )
    )
.Then("GitHub-Actions")
.Run();
