using HuskyIntegrationTests.Utilities;

namespace HuskyIntegrationTests;

public class JoinedStagedIndexTests(ITestOutputHelper output)
{
   private const string Setup = """
      set -eu
      mkdir -p /tmp/husky-joined-index
      cd /tmp/husky-joined-index
      git init -q --template=
      git config user.name Fixture
      git config user.email fixture@example.test
      git config core.autocrlf false
      git config core.hooksPath .husky
      git commit --no-verify -qm initial --allow-empty
      mkdir -p .husky src
      printf '%s\n' '{"tasks":[{"name":"check","command":"bash","pathMode":"relative","include":["**/*.txt"],"args":["format.sh","include=${staged:;}"]}]}' > .husky/task-runner.json
      """;

   [Theory]
   [InlineData(true)]
   [InlineData(false)]
   public async Task PartialSymlink_PreservesJoinedAndUnjoinedExecutionBehavior(bool joined)
   {
      var setup = joined ? Setup : Setup.Replace("include=${staged:;}", "${staged}", StringComparison.Ordinal);
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, setup + "\n" + """
         ln -s before src/link.txt
         git add src/link.txt
         ln -snf after src/link.txt
         cat > format.sh <<'EOF'
         touch formatter-ran
         test "$1" = 'include=src/link.txt' && test -L src/link.txt
         EOF
         status=0
         /root/.dotnet/tools/husky run --name check || status=$?
         test "$(git show :src/link.txt)" = 'before'
         test "$(readlink src/link.txt)" = 'after'
         """ + (joined ? "\ntest \"$status\" -eq 0 && test -f formatter-ran" : "\ntest \"$status\" -ne 0 && test ! -f formatter-ran"));
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTask_RejectsAnUnrepresentableStagedGitPathBeforeFormatting()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         path=$(printf 'src/file-\377.txt')
         printf 'staged\n' > "$path"
         git add -- "$path"
         printf 'touch formatter-ran\n' > format.sh
         status=0
         /root/.dotnet/tools/husky run --name check > output.log 2>&1 || status=$?
         cat output.log
         test "$status" -ne 0
         grep -q 'not valid UTF-8' output.log
         test ! -f formatter-ran
         test "$(git show ":$path")" = 'staged'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTask_ContinuesWhenAnUnrelatedUnstagedFilenameIsNotUtf8()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         path=$(printf 'src/unrelated-\377.bin')
         printf 'committed\n' > "$path"
         git add -- "$path"
         git commit --no-verify -qm unrelated
         printf 'unstaged\n' > "$path"
         printf 'staged\n' > src/a.txt
         git add -- src/a.txt
         cat > format.sh <<'EOF'
         printf 'formatted\n' > "${1#include=}"
         EOF
         /root/.dotnet/tools/husky run --name check
         test "$(git show :src/a.txt)" = 'formatted'
         test "$(git show ":$path")" = 'committed'
         test "$(cat "$path")" = 'unstaged'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTask_UsesAnExplicitRelativeOperandForDashPrefixedNames()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup.Replace("include=${staged:;}", "${staged:;}", StringComparison.Ordinal) + "\n" + """
         printf 'staged\n' > ./-sample.txt
         git add -- ./-sample.txt
         cat > format.sh <<'EOF'
         test "$1" = './-sample.txt' || exit 1
         printf 'formatted\n' > "$1"
         EOF
         /root/.dotnet/tools/husky run --name check
         test "$(git show :-sample.txt)" = 'formatted'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTask_RejectsAmbiguousNamesBeforeLaunchingTheFormatter()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         printf 'staged\n' > 'src/part;one.txt'
         printf 'staged\n' > src/other.txt
         git add -- 'src/part;one.txt' src/other.txt
         printf 'touch formatter-ran\n' > format.sh
         status=0
         /root/.dotnet/tools/husky run --name check > output.log 2>&1 || status=$?
         cat output.log
         test "$status" -ne 0
         grep -q 'contains the configured separator' output.log
         test ! -f formatter-ran
         test "$(git show ':src/part;one.txt')" = 'staged'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTask_PassesThroughAnExistingSinglePathArgumentContainingTheSeparator()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         printf 'staged\n' > 'src/part;one.txt'
         git add -- 'src/part;one.txt'
         cat > format.sh <<'EOF'
         test "$1" = 'include=src/part;one.txt' || exit 1
         printf 'formatted\n' > "${1#include=}"
         EOF
         /root/.dotnet/tools/husky run --name check
         test "$(git show ':src/part;one.txt')" = 'formatted'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTask_PreservesOrdinaryStagingWhenTheSameFileIsAlsoInTheJoinedList()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup.Replace("\"include=${staged:;}\"]",
         "\"include=${staged:;}\",\"${staged}\"]", StringComparison.Ordinal) + "\n" + """
         printf 'staged\n' > src/a.txt
         git add -- src/a.txt
         cat > format.sh <<'EOF'
         test "$1" = "include=$2" || exit 1
         rm "$2"
         EOF
         /root/.dotnet/tools/husky run --name check
         test -z "$(git ls-files -- src/a.txt)"
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTask_RejectsAnOverlappingMultiCharacterSeparator()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var setup = Setup.Replace("**/*.txt", "**/*", StringComparison.Ordinal)
         .Replace("${staged:;}", "${staged:::}", StringComparison.Ordinal);
      var result = await container.BashAsync(output, setup + "\n" + """
         printf 'staged\n' > 'src/a:'
         printf 'staged\n' > src/b
         git add -- 'src/a:' src/b
         printf 'touch formatter-ran\n' > format.sh
         status=0
         /root/.dotnet/tools/husky run --name check > output.log 2>&1 || status=$?
         cat output.log
         test "$status" -ne 0
         grep -q 'configured separator' output.log
         test ! -f formatter-ran
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTask_KeepsAnInlineDashPrefixedPathUnchanged()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         printf 'staged\n' > ./-sample.txt
         git add -- ./-sample.txt
         cat > format.sh <<'EOF'
         test "$1" = 'include=-sample.txt'
         EOF
         /root/.dotnet/tools/husky run --name check
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTask_NoPartialDoesNotRestageUnmatchedFiles()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         printf 'lower\n' > src/a.txt
         printf 'staged\n' > other.bin
         git add src/a.txt other.bin
         printf 'unstaged\n' > other.bin
         cat > format.sh <<'EOF'
         printf 'UPPER\n' > "${1#include=}"
         EOF
         /root/.dotnet/tools/husky run --name check --no-partial
         test "$(git show :src/a.txt)" = 'UPPER'
         test "$(git show :other.bin)" = 'staged'
         test "$(cat other.bin)" = 'unstaged'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTask_KeepsAnUnambiguousLegacyDashPrefixedListWhenDotIsTheSeparator()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var setup = Setup.Replace("**/*.txt", "**/*", StringComparison.Ordinal)
         .Replace("include=${staged:;}", "${staged:.}", StringComparison.Ordinal);
      var result = await container.BashAsync(output, setup + "\n" + """
         printf 'staged\n' > ./-a
         printf 'staged\n' > b
         git add -- ./-a b
         printf 'test "$1" = "-a.b"\n' > format.sh
         /root/.dotnet/tools/husky run --name check
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task OrdinaryStagedTask_SuppliesOnlyOneTemporaryOperandForRepeatedPaths()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var setup = Setup.Replace("\"include=${staged:;}\"]", "\"${staged}\",\"${staged}\"]", StringComparison.Ordinal);
      var result = await container.BashAsync(output, setup + "\n" + """
         printf 'staged\n' > src/a.txt
         git add -- src/a.txt
         printf 'unstaged\n' > src/a.txt
         cat > format.sh <<'EOF'
         test "$#" -eq 3 || exit 1
         test "$2" = 'src/a.txt' && test "$3" = 'src/a.txt' || exit 1
         test "$1" != 'src/a.txt' || exit 1
         printf 'formatted\n' >> "$1"
         EOF
         /root/.dotnet/tools/husky run --name check
         printf 'staged\nformatted\n' > expected
         git show :src/a.txt > actual
         cmp expected actual
         test "$(cat src/a.txt)" = 'unstaged'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task MixedStagedTask_DoesNotPassTheSameStagedCopyTwice()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var setup = Setup.Replace("\"include=${staged:;}\"]", "\"include=${staged:;}\",\"${staged}\"]", StringComparison.Ordinal);
      var result = await container.BashAsync(output, setup + "\n" + """
         printf 'staged\n' > src/a.txt
         git add -- src/a.txt
         printf 'unstaged\n' > src/a.txt
         cat > format.sh <<'EOF'
         printf 'formatted\n' >> "${1#include=}"
         printf 'formatted\n' >> "$2"
         EOF
         /root/.dotnet/tools/husky run --name check
         printf 'staged\nformatted\n' > expected-index
         git show :src/a.txt > actual-index
         cmp expected-index actual-index
         printf 'unstaged\nformatted\n' > expected-worktree
         cmp expected-worktree src/a.txt
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task MixedStagedTask_NoPartialKeepsTheLegacyUpdateScope()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var setup = Setup.Replace("\"include=${staged:;}\"]", "\"include=${staged:;}\",\"${staged}\"]", StringComparison.Ordinal);
      var result = await container.BashAsync(output, setup + "\n" + """
         printf 'staged\n' > src/a.txt
         printf 'staged\n' > other.bin
         git add -- src/a.txt other.bin
         cat > format.sh <<'EOF'
         test "$1" = "include=$2" || exit 1
         printf 'formatted\n' > "$2"
         printf 'formatted\n' > other.bin
         EOF
         /root/.dotnet/tools/husky run --name check --no-partial
         test "$(git show :src/a.txt)" = 'formatted'
         test "$(git show :other.bin)" = 'formatted'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTask_DoesNotFormatOrStageIntentToAddFiles()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         printf 'worktree\n' > src/a.txt
         git add -N -- src/a.txt
         cat > format.sh <<'EOF'
         touch formatter-ran
         printf 'formatted\n' > "${1#include=}"
         EOF
         /root/.dotnet/tools/husky run --name check
         test ! -f formatter-ran
         test -z "$(git diff --cached --ita-invisible-in-index --name-only)"
         test "$(cat src/a.txt)" = 'worktree'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTask_DoesNotOverwriteAChangeTheFormatterMadeToTheIndex()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         printf 'staged\n' > src/a.txt
         git add -- src/a.txt
         printf 'unstaged\n' > src/a.txt
         cat > format.sh <<'EOF'
         printf 'formatter-copy\n' > "${1#include=}"
         printf 'direct-index-change\n' > src/a.txt
         git add -- src/a.txt
         EOF
         status=0
         /root/.dotnet/tools/husky run --name check > output.log 2>&1 || status=$?
         cat output.log
         test "$status" -ne 0
         grep -q 'index changed while' output.log
         test "$(git show :src/a.txt)" = 'direct-index-change'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTask_LeavesThePartialIndexEntryWhenTheFormatterRemovesItsTemporaryFile()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         printf 'staged\n' > src/a.txt
         git add -- src/a.txt
         printf 'unstaged\n' > src/a.txt
         printf 'rm "${1#include=}"\n' > format.sh
         /root/.dotnet/tools/husky run --name check
         test "$(git show :src/a.txt)" = 'staged'
         test "$(cat src/a.txt)" = 'unstaged'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTask_PreservesALiteralBackslashInAPosixFilename()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         path='src/a\name.txt'
         printf 'staged\n' > "$path"
         git add -- "$path"
         cat > format.sh <<'EOF'
         test "$1" = 'include=src/a\name.txt' || exit 1
         printf 'formatted\n' > "${1#include=}"
         EOF
         /root/.dotnet/tools/husky run --name check
         test "$(git show ":$path")" = 'formatted'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task OrdinaryStagedTask_KeepsLegacyRawBytesForPartialFiles()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var setup = Setup.Replace("include=${staged:;}", "${staged}", StringComparison.Ordinal);
      var result = await container.BashAsync(output, setup + "\n" + """
         printf '/src/a.txt text working-tree-encoding=UTF-16LE\n' > .gitattributes
         printf 'l\000o\000w\000\n\000' > src/a.txt
         git add .gitattributes src/a.txt
         printf 'd\000i\000r\000t\000y\000\n\000' > src/a.txt
         cat > format.sh <<'EOF'
         test "$2" = 'src/a.txt' || exit 1
         printf 'low\n' > expected
         cmp expected "$1" || exit 1
         printf 'UP\n' > "$1"
         EOF
         /root/.dotnet/tools/husky run --name check
         test "$(git show :src/a.txt)" = 'UP'
         printf 'd\000i\000r\000t\000y\000\n\000' > expected-worktree
         cmp expected-worktree src/a.txt
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTask_UsesWorkingTreeEncodingForPartialFiles()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         printf '/src/a.txt text working-tree-encoding=UTF-16LE\n' > .gitattributes
         printf 'l\000o\000w\000\n\000' > src/a.txt
         git add .gitattributes src/a.txt
         printf 'd\000i\000r\000t\000y\000\n\000' > src/a.txt
         cat > format.sh <<'EOF'
         file=${1#include=}
         printf 'l\000o\000w\000\n\000' > expected
         cmp expected "$file" || exit 1
         printf 'U\000P\000\n\000' > "$file"
         EOF
         /root/.dotnet/tools/husky run --name check
         test "$(git show :src/a.txt)" = 'UP'
         printf 'd\000i\000r\000t\000y\000\n\000' > expected-worktree
         cmp expected-worktree src/a.txt
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Theory]
   [InlineData(true)]
   [InlineData(false)]
   public async Task JoinedTask_PreservesIndexWhenAFormatterRemovesTheFile(bool replaceWithDirectory)
   {
      var replacement = replaceWithDirectory ? "mkdir \"$file\"; printf 'output\\n' > \"$file/generated\"" : ":";
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + $$"""
         printf 'file\n' > src/a.txt
         git add src/a.txt
         cat > format.sh <<'EOF'
         file=${1#include=}
         rm "$file"
         {{replacement}}
         EOF
         /root/.dotnet/tools/husky run --name check
         test "$(git show :src/a.txt)" = 'file'
         test -z "$(git ls-files -- src/a.txt/generated)"
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTask_NormalizesPartialBlobUsingOriginalPathAttributes()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         printf '/src/a.txt text eol=lf\n' > .gitattributes
         printf 'lower\nbase\n' > src/a.txt
         git add .gitattributes src/a.txt
         printf 'lower\nunstaged\n' > src/a.txt
         cat > format.sh <<'EOF'
         file=${1#include=}
         printf 'UPPER\r\nBASE\r\n' > "$file"
         EOF
         /root/.dotnet/tools/husky run --name check
         git show :src/a.txt > actual
         printf 'UPPER\nBASE\n' > expected
         cmp expected actual
         printf 'lower\nunstaged\n' > original-working-copy
         cmp original-working-copy src/a.txt
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }
}
