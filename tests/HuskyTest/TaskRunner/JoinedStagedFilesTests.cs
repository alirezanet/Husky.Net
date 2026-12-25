using System.Text.Json;
using CliWrap;
using CliWrap.Buffered;
using Husky.Cli;
using Xunit;

namespace HuskyTest.TaskRunner;

public class JoinedStagedFilesTests : IDisposable
{
   private readonly string _repo = Directory.CreateTempSubdirectory("husky-staged-").FullName;

   private static readonly string Dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
   private static readonly string HuskyDll = typeof(RunCommand).Assembly.Location;

#if DEBUG
   [Theory(Skip = "The Husky CLI runs interactively in Debug; run this test in Release.")]
#else
   [Theory]
#endif
   [InlineData(true, false, "relative")]
   [InlineData(true, true, "relative")]
   [InlineData(true, true, "absolute")]
   [InlineData(false, true, "relative")]
   public async Task FormatStagedBlobsWithoutIncludingUnstagedEdits(bool joined, bool partial, string pathMode)
   {
      await Run("git", "init", "--quiet", "--template=");
      await Run("git", "config", "--local", "core.hooksPath", ".husky");
      await Run("git", "config", "--local", "core.autocrlf", "false");
      await Run("git", "-c", "user.name=Husky Test", "-c", "user.email=husky@example.test",
         "commit", "--quiet", "--allow-empty", "-m", "Initial commit");

      const string firstPath = "a file.txt";
      const string secondPath = "b.txt";
      Write(firstPath, "staged-a\nbase\n");
      Write(secondPath, "staged-b\n");
      await Run("git", "add", "--", firstPath, secondPath);
      if (partial)
         Write(firstPath, "staged-a\nunstaged-only\n");

      Write("format.csx", """
         var joined = Args[0] == "joined";
         if (joined && (Args.Count != 2 || !Args[1].StartsWith("include=")))
            throw new Exception("Expected a single include argument");
         var files = new List<string>();
         if (joined)
            files.AddRange(Args[1].Substring(8).Split(';'));
         else
            for (var i = 1; i < Args.Count; i++)
               files.Add(Args[i]);
         foreach (var file in files)
            File.WriteAllText(file, File.ReadAllText(file).ToUpperInvariant());
         """);
      Directory.CreateDirectory(Path.Combine(_repo, ".husky"));
      Write(".husky/task-runner.json", JsonSerializer.Serialize(new
      {
         tasks = new[]
         {
            new
            {
               name = "format",
               command = Dotnet,
               include = new[] { "**/*.txt" },
               pathMode,
               args = new[]
               {
                  HuskyDll, "exec", "format.csx", "--no-cache", "--args",
                  joined ? "joined" : "unjoined", joined ? "include=${staged:;}" : "${staged}"
               }
            }
         }
      }));

      await Run(Dotnet, HuskyDll, "run", "--name", "format");

      Assert.Equal("STAGED-A\nBASE\n", await Run("git", "show", $":{firstPath}"));
      Assert.Equal("STAGED-B\n", await Run("git", "show", $":{secondPath}"));
      Assert.Equal("STAGED-B\n", File.ReadAllText(Path.Combine(_repo, secondPath)));
      var firstWorkingCopy = File.ReadAllText(Path.Combine(_repo, firstPath));
      if (joined && partial)
         Assert.Equal("staged-a\nunstaged-only\n", firstWorkingCopy);
      else if (partial)
         Assert.Equal("STAGED-A\nUNSTAGED-ONLY\n", firstWorkingCopy);
      else
         Assert.Equal("STAGED-A\nBASE\n", firstWorkingCopy);
      Assert.Equal(new[] { firstPath, secondPath }, Directory.GetFiles(_repo, "*.txt")
         .Select(Path.GetFileName).OrderBy(path => path, StringComparer.Ordinal));
   }

   private void Write(string path, string content) => File.WriteAllText(Path.Combine(_repo, path), content);

   private async Task<string> Run(string command, params string[] args)
   {
      using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
      var result = await CliWrap.Cli.Wrap(command)
         .WithWorkingDirectory(_repo)
         .WithArguments(args)
         .WithEnvironmentVariables(env =>
         {
            foreach (string key in Environment.GetEnvironmentVariables().Keys)
               if (key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase) ||
                   key.StartsWith("HUSKY_", StringComparison.OrdinalIgnoreCase))
                  env.Set(key, null);
            env.Set("HUSKY", "0");
            env.Set("GIT_CONFIG_NOSYSTEM", "1");
            env.Set("GIT_CONFIG_GLOBAL", OperatingSystem.IsWindows() ? "NUL" : "/dev/null");
         })
         .WithValidation(CommandResultValidation.None)
         .ExecuteBufferedAsync(timeout.Token);
      Assert.True(result.ExitCode == 0,
         $"{command} {string.Join(' ', args)} exited with {result.ExitCode}\n{result.StandardOutput}\n{result.StandardError}");
      return result.StandardOutput;
   }

   public void Dispose()
   {
      // Git makes loose objects read-only on Windows.
      if (OperatingSystem.IsWindows())
         foreach (var file in Directory.EnumerateFiles(_repo, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
      Directory.Delete(_repo, recursive: true);
   }
}
