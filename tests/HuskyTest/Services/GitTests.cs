using CliFx.Exceptions;
using CliFx.Infrastructure;
using FluentAssertions;
using Husky.Services;
using Husky.Services.Contracts;
using Husky.Stdout;
using NSubstitute;
using Xunit;

namespace HuskyTest.Services
{
   public class GitTests
   {
      private readonly FakeInMemoryConsole _console;
      private readonly ICliWrap _cliWrap;

      public GitTests()
      {
         _console = new FakeInMemoryConsole();
         LoggerEx.logger = new Logger(_console);

         // sub
         _cliWrap = Substitute.For<ICliWrap>();
         _cliWrap.ExecUtf8Async("git", "ls-files -z --full-name -- :/", true).Returns(Task.FromResult(string.Empty));
         var now = DateTime.UtcNow;
         _cliWrap.ExecBufferedAsync("git", "rev-parse --show-toplevel")
            .Returns(Task.FromResult(new CliWrap.Buffered.BufferedCommandResult(0, now, now, Path.GetTempPath(), string.Empty)));
      }

      [Fact]
      public async Task GetStagedFiles_WhenGitReturnExitCodeDifferentThanZero_ThrowCommandException()
      {
         // Arrange
         var git = new Git(_cliWrap);
         _cliWrap.ExecUtf8Async(Arg.Any<string>(), Arg.Any<string>()).Returns(Task.FromException<string>(new InvalidOperationException()));

         // Act
         Func<Task> act = async () => await git.GetStagedFilesAsync();

         // Assert
         await act.Should()
            .ThrowAsync<CommandException>()
            .WithMessage("Could not find the staged files");
      }

      [Fact]
      public async Task GetStagedFiles_Return_StagedFiles()
      {
         // Arrange
         var git = new Git(_cliWrap);
         var gitOutput = "myfile.cs\0mysecondfile.cs\0src/mythirdfile.cs\0";
         _cliWrap.ExecUtf8Async("git", "diff --staged --name-only -z --no-relative --no-ext-diff --diff-filter=AM --ita-invisible-in-index").Returns(Task.FromResult(gitOutput));

         // Act
         var stagedFiles = await git.GetStagedFilesAsync();

         // Assert
         stagedFiles.Should()
            .NotBeEmpty()
            .And
            .HaveCount(3)
            .And
            .Contain(new List<string>
            {
               "myfile.cs",
               "mysecondfile.cs",
               "src/mythirdfile.cs"
            });
      }

      [Fact]
      public async Task GetStagedFiles_WithSpacesInPath_Return_StagedFiles()
      {
         // Arrange
         var git = new Git(_cliWrap);
         var gitOutput = "src/Private Assemblies/MyController.cs\0My Project/Test.cs\0 file with spaces.cs\0";
         _cliWrap.ExecUtf8Async("git", "diff --staged --name-only -z --no-relative --no-ext-diff --diff-filter=AM --ita-invisible-in-index").Returns(Task.FromResult(gitOutput));

         // Act
         var stagedFiles = await git.GetStagedFilesAsync();

         // Assert
         stagedFiles.Should()
            .NotBeEmpty()
            .And
            .HaveCount(3)
            .And
            .Contain(new List<string>
            {
               "src/Private Assemblies/MyController.cs",
               "My Project/Test.cs",
               " file with spaces.cs"
            });
      }

      [Fact]
      public async Task GetStagedFiles_RejectsLiteralBackslashOnWindows()
      {
         if (!OperatingSystem.IsWindows())
            return;

         var git = new Git(_cliWrap);
         _cliWrap.ExecUtf8Async("git", "diff --staged --name-only -z --no-relative --no-ext-diff --diff-filter=AM --ita-invisible-in-index")
            .Returns(Task.FromResult("src\\file.cs\0"));

         Func<Task> read = async () => await git.GetStagedFilesAsync();
         await read.Should().ThrowAsync<CommandException>().WithMessage("*cannot be represented on Windows*");
      }

      [Fact]
      public async Task GetStagedFiles_RejectsReservedDeviceNameOnWindows()
      {
         if (!OperatingSystem.IsWindows())
            return;

         var git = new Git(_cliWrap);
         _cliWrap.ExecUtf8Async("git", "diff --staged --name-only -z --no-relative --no-ext-diff --diff-filter=AM --ita-invisible-in-index")
            .Returns(Task.FromResult("src/NUL.txt\0"));

         Func<Task> read = async () => await git.GetStagedFilesAsync();
         await read.Should().ThrowAsync<CommandException>().WithMessage("*cannot be represented on Windows*");
      }

      [Fact]
      public async Task GetStagedFiles_RejectsACaseAliasOfAnUnchangedIndexEntryOnWindows()
      {
         if (!OperatingSystem.IsWindows())
            return;

         var directory = Directory.CreateTempSubdirectory("husky-case-");
         try
         {
            File.WriteAllText(Path.Combine(directory.FullName, "File.cs"), "file");
            if (!File.Exists(Path.Combine(directory.FullName, "file.cs")))
               return; // This volume does not resolve a case alias.
            MockWindowsIndex(directory.FullName, "File.cs\0", "File.cs\0file.cs\0");

            Func<Task> read = async () => await new Git(_cliWrap).GetStagedFilesAsync();
            await read.Should().ThrowAsync<CommandException>().WithMessage("*aliases another index entry on Windows*");
         }
         finally
         {
            directory.Delete(recursive: true);
         }
      }

      [Fact]
      public async Task GetStagedFiles_RejectsAmbiguousMissingCaseVariantsOnWindows()
      {
         if (!OperatingSystem.IsWindows())
            return;

         var directory = Directory.CreateTempSubdirectory("husky-case-");
         try
         {
            MockWindowsIndex(directory.FullName, "File.cs\0file.cs\0", "File.cs\0file.cs\0");
            Func<Task> read = async () => await new Git(_cliWrap).GetStagedFilesAsync();
            await read.Should().ThrowAsync<CommandException>().WithMessage("*cannot distinguish case-only index paths on Windows*");
         }
         finally
         {
            directory.Delete(recursive: true);
         }
      }

      [Fact]
      public async Task GetStagedFiles_RejectsACaseAliasOfAnUntrackedWorktreeFileOnWindows()
      {
         if (!OperatingSystem.IsWindows())
            return;

         var directory = Directory.CreateTempSubdirectory("husky-case-");
         try
         {
            File.WriteAllText(Path.Combine(directory.FullName, "file.cs"), "file");
            if (!File.Exists(Path.Combine(directory.FullName, "File.cs")))
               return;
            MockWindowsIndex(directory.FullName, "File.cs\0", "File.cs\0");

            Func<Task> read = async () => await new Git(_cliWrap).GetStagedFilesAsync();
            await read.Should().ThrowAsync<CommandException>().WithMessage("*resolves to a different Windows filename*");
         }
         finally
         {
            directory.Delete(recursive: true);
         }
      }

      private void MockWindowsIndex(string root, string staged, string index)
      {
         var now = DateTime.UtcNow;
         _cliWrap.ExecBufferedAsync("git", "rev-parse --show-toplevel")
            .Returns(Task.FromResult(new CliWrap.Buffered.BufferedCommandResult(0, now, now, root, string.Empty)));
         _cliWrap.ExecUtf8Async("git", "diff --staged --name-only -z --no-relative --no-ext-diff --diff-filter=AM --ita-invisible-in-index")
            .Returns(Task.FromResult(staged));
         _cliWrap.ExecUtf8Async("git", "ls-files -z --full-name -- :/", true).Returns(Task.FromResult(index));
      }

      [Fact]
      public async Task ExecAsync_WithArrayArgs_CallsCliWrapWithArrayArgs()
      {
         // Arrange
         var git = new Git(_cliWrap);
         var now = DateTime.UtcNow;
         var args = new[] { "add", "src/Private Assemblies/Test.cs", "My Project/File.cs" };
         _cliWrap.ExecDirectAsync("git", Arg.Is<IEnumerable<string>>(a => a.SequenceEqual(args)))
            .Returns(Task.FromResult(new CliWrap.CommandResult(0, now, now)));

         // Act
         await git.ExecAsync(args);

         // Assert
         await _cliWrap.Received(1).ExecDirectAsync("git", Arg.Is<IEnumerable<string>>(a => a.SequenceEqual(args)));
      }

      [Fact]
      public async Task ExecBufferedAsync_WithArrayArgs_CallsCliWrapWithArrayArgs()
      {
         // Arrange
         var git = new Git(_cliWrap);
         var now = DateTime.UtcNow;
         var args = new[] { "hash-object", "-w", "src/Private Assemblies/temp.cs" };
         _cliWrap.ExecBufferedAsync("git", Arg.Is<IEnumerable<string>>(a => a.SequenceEqual(args)))
            .Returns(Task.FromResult(new CliWrap.Buffered.BufferedCommandResult(0, now, now, "abc123", string.Empty)));

         // Act
         var result = await git.ExecBufferedAsync(args);

         // Assert
         await _cliWrap.Received(1).ExecBufferedAsync("git", Arg.Is<IEnumerable<string>>(a => a.SequenceEqual(args)));
         result.StandardOutput.Should().Be("abc123");
      }
   }
}
