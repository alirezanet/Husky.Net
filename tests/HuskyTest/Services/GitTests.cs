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
      }

      [Fact]
      public async Task GetStagedFiles_WhenGitReturnExitCodeDifferentThanZero_ThrowCommandException()
      {
         // Arrange
         var git = new Git(_cliWrap);
         var now = DateTime.UtcNow;
         _cliWrap.ExecBufferedAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(Task.FromResult(new CliWrap.Buffered.BufferedCommandResult(1, now, now, string.Empty, string.Empty)));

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
         var now = DateTime.UtcNow;
         var gitOutput = $"myfile.cs{Environment.NewLine}mysecondfile.cs{Environment.NewLine}src\\mythirdfile.cs";
         _cliWrap.ExecBufferedAsync("git", "diff --staged --name-only --no-ext-diff --diff-filter=AM").Returns(Task.FromResult(new CliWrap.Buffered.BufferedCommandResult(0, now, now, gitOutput, string.Empty)));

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
               "src\\mythirdfile.cs"
            });
      }

      [Fact]
      public async Task GetStagedFiles_WithSpacesInPath_Return_StagedFiles()
      {
         // Arrange
         var git = new Git(_cliWrap);
         var now = DateTime.UtcNow;
         var gitOutput = $"src/Private Assemblies/MyController.cs{Environment.NewLine}My Project/Test.cs{Environment.NewLine}file with spaces.cs";
         _cliWrap.ExecBufferedAsync("git", "diff --staged --name-only --no-ext-diff --diff-filter=AM").Returns(Task.FromResult(new CliWrap.Buffered.BufferedCommandResult(0, now, now, gitOutput, string.Empty)));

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
               "file with spaces.cs"
            });
      }

      [Theory]
      [InlineData(0, "true\n\n", true)] // top level, incl. linked worktrees and `--separate-git-dir` checkouts
      [InlineData(0, "true\n../\n", false)] // subdirectory of a working tree
      [InlineData(0, "false\n", false)] // bare repository or inside the git directory
      [InlineData(128, "", false)] // not a git repository
      public async Task IsWorkTreeRoot_ReturnsTrue_OnlyAtTheTopLevelOfAWorkingTree(int exitCode, string gitOutput, bool expected)
      {
         // Arrange
         var git = new Git(_cliWrap);
         var now = DateTime.UtcNow;
         const string path = "/repo";
         _cliWrap.ExecBufferedAsync("git", $"-C \"{path}\" rev-parse --is-inside-work-tree --show-cdup")
            .Returns(Task.FromResult(new CliWrap.Buffered.BufferedCommandResult(exitCode, now, now, gitOutput, string.Empty)));

         // Act
         var isWorkTreeRoot = await git.IsWorkTreeRoot(path);

         // Assert
         isWorkTreeRoot.Should().Be(expected);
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
