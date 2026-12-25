using System.IO.Abstractions;
using System.Text.Json;
using CliFx.Exceptions;
using CliWrap;
using CliWrap.Buffered;
using Husky.Cli;
using Husky.Services.Contracts;
using Husky.TaskRunner;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace HuskyTest.TaskRunner;

[CollectionDefinition("Joined Windows tests using the global logger", DisableParallelization = true)]
public sealed class JoinedWindowsLoggerCollection;

[Collection("Joined Windows tests using the global logger")]
public sealed class JoinedRestagingWindowsTests : IDisposable
{
   private readonly string _repo = Directory.CreateTempSubdirectory("husky-joined-").FullName;

#if DEBUG
   [Theory(Skip = "The Husky CLI runs interactively in Debug; run this test in Release.")]
#else
   [Theory]
#endif
   [InlineData(false)]
   [InlineData(true)]
   public async Task JoinedEditsInLaterWindowsBatchesAreRestaged(bool noPartial)
   {
      if (!OperatingSystem.IsWindows())
         return;

      await Run("git", "init", "--quiet", "--template=");
      await Run("git", "config", "core.hooksPath", ".husky");
      await Run("git", "-c", "user.name=Husky Test", "-c", "user.email=test@example.test", "commit", "--quiet", "--allow-empty", "-m", "Initial");
      Write("a.txt", "staged-a");
      Write("b.txt", "staged-b");
      await Run("git", "add", "--", "a.txt", "b.txt");
      Write("format.csx", $$"""
         if (Args[1] != "include=a.txt;b.txt" && Args[1] != "include=b.txt;a.txt")
            throw new Exception("Joined argument was not preserved");
         if ({{(!noPartial ? "true" : "false")}} && Args.Count == 3)
         {
            if (Args[2] == "a.txt")
               File.WriteAllText("b.txt", "edited-before-its-ordinary-batch");
            else if (File.ReadAllText(Args[2]) != "staged-b")
               throw new Exception("Joined re-staging changed the later ordinary batch's staged input");
         }
         if (Args.Count == 2)
         {
            File.WriteAllText("a.txt", "formatted-by-later-batch");
            File.AppendAllText("later-batches", "ran\n");
         }
         """);
      Directory.CreateDirectory(Path.Combine(_repo, ".husky"));
      var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
      var husky = typeof(RunCommand).Assembly.Location;
      Write(".husky/task-runner.json", JsonSerializer.Serialize(new
      {
         tasks = new[] { new {name = "format", command = dotnet, include = new[] { "*.txt" },
            args = new[] { husky, "exec", "format.csx", "--no-cache", "--args", new string('x', 14000), "include=${staged:;}", "${staged}" } } }
      }));

      await Run(dotnet, noPartial ? [husky, "run", "--name", "format", "--no-partial"] : [husky, "run", "--name", "format"]);

      Assert.True(File.Exists(Path.Combine(_repo, "later-batches")), "The test must run a joined-only batch after the ordinary batches.");
      Assert.Equal("formatted-by-later-batch", await Run("git", "show", ":a.txt"));
      Assert.Equal("staged-b", await Run("git", "show", ":b.txt"));
      if (!noPartial)
         Assert.Equal("edited-before-its-ordinary-batch", File.ReadAllText(Path.Combine(_repo, "b.txt")));
   }

   [Theory]
   [InlineData(false, false)]
   [InlineData(true, false)]
   [InlineData(false, true)]
   public async Task JoinedWindowsBatchesDoNotOverwriteIndexChangesBetweenInvocations(bool mixed, bool unstage)
   {
      if (!OperatingSystem.IsWindows())
         return;

      await Run("git", "init", "--quiet", "--template=");
      await Run("git", "-c", "user.name=Husky Test", "-c", "user.email=test@example.test", "commit", "--quiet", "--allow-empty", "-m", "Initial");
      Write("a.txt", "staged-a");
      var files = mixed ? new[] { "a.txt", "b.txt" } : new[] { "a.txt" };
      if (mixed)
         Write("b.txt", "staged-b");
      await Run("git", ["add", "--", .. files]);
      var git = Substitute.For<IGit>();
      git.GetGitPathAsync().Returns(Task.FromResult(_repo));
      git.GetStagedFilesAsync().Returns(Task.FromResult(files));
      git.GetDiffNameOnlyAsync().Returns(Task.FromResult(Array.Empty<string>()));
      git.ExecAsync(Arg.Any<IEnumerable<string>>()).Returns(call => CliWrap.Cli.Wrap("git").WithWorkingDirectory(_repo)
         .WithArguments(call.Arg<IEnumerable<string>>()).ExecuteAsync().Task);
      var cli = Substitute.For<ICliWrap>();
      var formatted = 0;
      var separatelyStaged = false;
      var readsAfterFirstWrite = 0;
      cli.RunCommandAsync("formatter", Arg.Any<IEnumerable<string>>(), _repo, Arg.Any<OutputTypes>())
         .Returns(_ =>
         {
            Write("a.txt", $"formatted-{++formatted}");
            return CliWrap.Cli.Wrap("git").WithArguments("--version").WithStandardOutputPipe(PipeTarget.Null).ExecuteAsync().Task;
         });
      cli.Wrap("git").Returns(_ =>
      {
         // Inject a separate write only after the first batch's publication is visible in the real index.
         if (formatted == 1 && !separatelyStaged && Run("git", "show", ":a.txt").GetAwaiter().GetResult() == "formatted-1"
            && ++readsAfterFirstWrite == (mixed ? 2 : 1))
         {
            if (unstage)
               Run("git", "rm", "--cached", "--", "a.txt").GetAwaiter().GetResult();
            else
            {
               Write("a.txt", "separately staged");
               Run("git", "add", "--", "a.txt").GetAwaiter().GetResult();
            }
            separatelyStaged = true;
         }
         return CliWrap.Cli.Wrap("git").WithWorkingDirectory(_repo).WithEnvironmentVariables(env => env.Set("GIT_CONFIG_GLOBAL", "NUL"));
      });
      using var services = new ServiceCollection().AddSingleton(git).AddSingleton(cli).AddSingleton<IFileSystem, FileSystem>().BuildServiceProvider();
      Husky.Stdout.LoggerEx.logger ??= Substitute.For<Husky.Stdout.ILogger>();
      var factory = new ExecutableTaskFactory(services, git, new ArgumentParser(git));
      var padding = new string('x', 9000);
      var task = await factory.CreateAsync(new HuskyTask { Command = "formatter", Cwd = _repo,
         Args = mixed ? [padding, "${staged:;}", "${staged}"] : [padding, "${staged:;}"] }, Substitute.For<IRunOption>());
      var batches = Assert.IsType<ChunkTask>(task);

      if (mixed || unstage)
      {
         await batches.Execute();
         Assert.Equal(batches.Chunks.Length, formatted);
      }
      else
      {
         var error = await Assert.ThrowsAsync<CommandException>(() => batches.Execute());
         Assert.Contains("index changed", error.Message, StringComparison.OrdinalIgnoreCase);
      }

      Assert.True(separatelyStaged);
      if (unstage)
         Assert.Empty(await Run("git", "ls-files", "--", "a.txt"));
      else
         Assert.Equal("separately staged", await Run("git", "show", ":a.txt"));
   }

   private void Write(string path, string content) => File.WriteAllText(Path.Combine(_repo, path), content);

   private async Task<string> Run(string command, params string[] args)
   {
      using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
      var result = await CliWrap.Cli.Wrap(command).WithWorkingDirectory(_repo).WithArguments(args)
         .WithEnvironmentVariables(env =>
         {
            foreach (string key in Environment.GetEnvironmentVariables().Keys)
               if (key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase) || key.StartsWith("HUSKY_", StringComparison.OrdinalIgnoreCase))
                  env.Set(key, null);
            env.Set("HUSKY", "0");
            env.Set("GIT_CONFIG_NOSYSTEM", "1");
            env.Set("GIT_CONFIG_GLOBAL", "NUL");
         }).WithValidation(CommandResultValidation.None).ExecuteBufferedAsync(timeout.Token);
      Assert.True(result.ExitCode == 0, result.StandardOutput + result.StandardError);
      return result.StandardOutput;
   }

   public void Dispose()
   {
      if (OperatingSystem.IsWindows())
         foreach (var file in Directory.EnumerateFiles(_repo, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
      Directory.Delete(_repo, recursive: true);
   }
}
