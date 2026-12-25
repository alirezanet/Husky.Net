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

#if DEBUG
   [Theory(Skip = "The Husky CLI runs interactively in Debug; run this test in Release.")]
#else
   [Theory]
#endif
   [InlineData(false)]
   [InlineData(true)]
   public async Task LongWindowsCommand_KeepsJoinedArgumentIntactWithoutEmptyChunks(bool mixed)
   {
      if (!OperatingSystem.IsWindows())
         return;

      await Run("git", "init", "--quiet", "--template=");
      await Run("git", "config", "--local", "core.hooksPath", ".husky");
      Write("ordinary.txt", "ordinary");
      await Run("git", "add", "--", "ordinary.txt");
      await Run("git", "-c", "user.name=Husky Test", "-c", "user.email=husky@example.test",
         "commit", "--quiet", "-m", "Initial commit");
      Write("a.txt", "a");
      Write("b.txt", "b");
      await Run("git", "add", "--", "a.txt", "b.txt");
      Write("format.csx", """
         if (Args[0].Length != 14000) throw new Exception("Padding argument changed");
         var recorded = new List<string>();
         for (var i = 1; i < Args.Count; i++) recorded.Add(Args[i]);
         File.AppendAllText("invocations", string.Join(" ", recorded) + "\n");
         """);
      Directory.CreateDirectory(Path.Combine(_repo, ".husky"));
      var args = new List<string>
      {
         HuskyDll, "exec", "format.csx", "--no-cache", "--args", new string('x', 14000), "include=${staged:;}"
      };
      if (mixed)
         args.Add("${git-files}");
      Write(".husky/task-runner.json", JsonSerializer.Serialize(new
      {
         tasks = new[] { new { name = "format", command = Dotnet, include = new[] { "**/*.txt" }, args } }
      }));

      await Run(Dotnet, HuskyDll, "run", "--name", "format");

      var invocations = File.ReadAllLines(Path.Combine(_repo, "invocations"));
      Assert.Equal(mixed ? 3 : 1, invocations.Length);
      var ordinaryPaths = new List<string>();
      foreach (var invocation in invocations)
      {
         var arguments = invocation.Split(' ');
         Assert.Equal(mixed ? 2 : 1, arguments.Length);
         Assert.StartsWith("include=", arguments[0]);
         Assert.Equal(new[] { "a.txt", "b.txt" }, arguments[0][8..].Split(';').OrderBy(path => path, StringComparer.Ordinal));
         if (mixed)
            ordinaryPaths.Add(arguments[1]);
      }
      if (mixed)
         Assert.Equal(new[] { "a.txt", "b.txt", "ordinary.txt" }, ordinaryPaths.OrderBy(path => path, StringComparer.Ordinal));
   }

#if DEBUG
   [Fact(Skip = "The Husky CLI runs interactively in Debug; run this test in Release.")]
#else
   [Fact]
#endif
   public async Task JoinedWindowsCommand_ReportsWhenTemporaryPathExceedsNativeLimit()
   {
      if (!OperatingSystem.IsWindows())
         return;

      await Run("git", "init", "--quiet", "--template=");
      await Run("git", "config", "--local", "core.hooksPath", ".husky");
      Write("a.txt", "staged");
      await Run("git", "add", "--", "a.txt");
      Write("a.txt", "unstaged");
      Write("format.csx", "File.WriteAllText(\"ran\", \"yes\");");

      var args = new[] { HuskyDll, "exec", "format.csx", "--no-cache", "--args", "pad", "include=a.txt" };
      var overhead = CliWrap.Cli.Wrap(Dotnet).WithArguments(args).Arguments.Length + Dotnet.Length + 4 - args[5].Length;
      args[5] = new string('x', 32764 - overhead);
      args[6] = "include=${staged:;}";
      Directory.CreateDirectory(Path.Combine(_repo, ".husky"));
      Write(".husky/task-runner.json", JsonSerializer.Serialize(new
      {
         tasks = new[] { new { name = "format", command = Dotnet, include = new[] { "**/*.txt" }, args } }
      }));

      var result = await RunCommand(Dotnet, HuskyDll, "run", "--name", "format");
      Assert.NotEqual(0, result.ExitCode);
      Assert.Contains("joined staged argument exceeds the Windows command-line limit", result.StandardOutput + result.StandardError);
      Assert.False(File.Exists(Path.Combine(_repo, "ran")));
      Assert.Equal("staged", await Run("git", "show", ":a.txt"));
      Assert.Equal("unstaged", File.ReadAllText(Path.Combine(_repo, "a.txt")));
      Assert.Single(Directory.GetFiles(_repo, "*.txt"));
   }

#if DEBUG
   [Theory(Skip = "The Husky CLI runs interactively in Debug; run this test in Release.")]
#else
   [Theory]
#endif
   [InlineData(false)]
   [InlineData(true)]
   public async Task JoinedWindowsCommand_RestagesPathsWithoutBuildingAnOversizeGitCommand(bool noPartial)
   {
      if (!OperatingSystem.IsWindows())
         return;

      await Run("git", "init", "--quiet", "--template=");
      await Run("git", "config", "--local", "core.hooksPath", ".husky");
      var files = Enumerable.Range(0, 300).Select(i => $"f{i:000} {new string('x', 98)}.txt").ToArray();
      foreach (var file in files)
         Write(file, "original");
      await Run("git", "add", "--", ".");
      Write("format.csx", """
         foreach (var file in Args[0][8..].Split(';'))
            File.WriteAllText(file, "formatted");
         """);
      Directory.CreateDirectory(Path.Combine(_repo, ".husky"));
      Write(".husky/task-runner.json", JsonSerializer.Serialize(new
      {
         tasks = new[] { new { name = "format", command = Dotnet, include = new[] { "**/*.txt" },
            args = new[] { HuskyDll, "exec", "format.csx", "--no-cache", "--args", "include=${staged:;}" } } }
      }));

      var invocation = new List<string> { HuskyDll, "run", "--name", "format" };
      if (noPartial)
         invocation.Add("--no-partial");
      await Run(Dotnet, invocation.ToArray());

      Assert.Equal("formatted", await Run("git", "show", $":{files[0]}"));
      Assert.Empty(await Run("git", "diff", "--name-only"));
   }

#if DEBUG
   [Fact(Skip = "The Husky CLI runs interactively in Debug; run this test in Release.")]
#else
   [Fact]
#endif
   public async Task WindowsChunks_KeepMixedPartialPathsConsistentInEveryJoinedArgument()
   {
      if (!OperatingSystem.IsWindows())
         return;

      await Run("git", "init", "--quiet", "--template=");
      await Run("git", "config", "--local", "core.hooksPath", ".husky");
      await Run("git", "-c", "user.name=Husky Test", "-c", "user.email=husky@example.test",
         "commit", "--quiet", "--allow-empty", "-m", "Initial commit");
      Write("a.txt", "staged-a");
      Write("b.txt", "staged-b");
      await Run("git", "add", "--", ".");
      Write("a.txt", "unstaged-a");
      Write("format.csx", """
         if (Args[1] != "include=a.txt;b.txt" && Args[1] != "include=b.txt;a.txt")
            throw new Exception("A joined operand changed between chunks");
         File.AppendAllText("invocations", "ran\n");
         """);
      Directory.CreateDirectory(Path.Combine(_repo, ".husky"));
      Write(".husky/task-runner.json", JsonSerializer.Serialize(new
      {
         tasks = new[] { new { name = "format", command = Dotnet, include = new[] { "**/*.txt" },
            args = new[] { HuskyDll, "exec", "format.csx", "--no-cache", "--args", new string('x', 14000),
               "include=${staged:;}", "${staged}" } } }
      }));

      await Run(Dotnet, HuskyDll, "run", "--name", "format");

      Assert.Equal(2, File.ReadAllLines(Path.Combine(_repo, "invocations")).Length);
      Assert.Equal("staged-a", await Run("git", "show", ":a.txt"));
      Assert.Equal("unstaged-a", File.ReadAllText(Path.Combine(_repo, "a.txt")));
   }

#if DEBUG
   [Theory(Skip = "The Husky CLI runs interactively in Debug; run this test in Release.")]
#else
   [Theory]
#endif
   [InlineData(true)]
   [InlineData(false)]
   public async Task WindowsChunks_LeaveRestagingToTheOrdinaryOwner(bool ownerSucceeds)
   {
      if (!OperatingSystem.IsWindows())
         return;

      await Run("git", "init", "--quiet", "--template=");
      await Run("git", "config", "--local", "core.hooksPath", ".husky");
      await Run("git", "-c", "user.name=Husky Test", "-c", "user.email=husky@example.test",
         "commit", "--quiet", "--allow-empty", "-m", "Initial commit");
      Write("a.txt", "staged-a");
      Write("b.txt", "staged-b");
      await Run("git", "add", "--", ".");
      Write("format.csx", $$"""
         if (Args[2] == "a.txt")
            File.WriteAllText("b.txt", "touched-by-first");
         else
         {
            if (Args.Count != 4 || Args[3] != "b.txt" || File.ReadAllText(Args[2]) != "staged-b")
               throw new Exception("The earlier chunk re-staged b.txt too soon");
            if ({{(ownerSucceeds ? "false" : "true")}})
               throw new Exception("Deliberate owner failure");
            File.WriteAllText(Args[2], "formatted-staged-b");
         }
         """);
      Directory.CreateDirectory(Path.Combine(_repo, ".husky"));
      Write(".husky/task-runner.json", JsonSerializer.Serialize(new
      {
         tasks = new[] { new { name = "format", command = Dotnet, include = new[] { "**/*.txt" },
            args = new[] { HuskyDll, "exec", "format.csx", "--no-cache", "--args", new string('x', 14000),
               "include=${staged:;}", "${staged}" } } }
      }));

      var result = await RunCommand(Dotnet, HuskyDll, "run", "--name", "format");
      if (ownerSucceeds)
         Assert.True(result.ExitCode == 0, result.StandardOutput + result.StandardError);
      else
      {
         Assert.NotEqual(0, result.ExitCode);
         Assert.Contains("Deliberate owner failure", result.StandardOutput + result.StandardError);
      }
      Assert.Equal(ownerSucceeds ? "formatted-staged-b" : "staged-b", await Run("git", "show", ":b.txt"));
      Assert.Equal("touched-by-first", File.ReadAllText(Path.Combine(_repo, "b.txt")));
   }

   private void Write(string path, string content) => File.WriteAllText(Path.Combine(_repo, path), content);

   private async Task<string> Run(string command, params string[] args)
   {
      var result = await RunCommand(command, args);
      Assert.True(result.ExitCode == 0,
         $"{command} {string.Join(' ', args)} exited with {result.ExitCode}\n{result.StandardOutput}\n{result.StandardError}");
      return result.StandardOutput;
   }

   private async Task<BufferedCommandResult> RunCommand(string command, params string[] args)
   {
      using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
      return await CliWrap.Cli.Wrap(command)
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
