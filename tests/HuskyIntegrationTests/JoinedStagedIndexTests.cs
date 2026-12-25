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
   public async Task JoinedTask_PreservesAnIndexUpdateMadeAfterReadingTheStagedEntry()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         printf 'staged\n' > src/a.txt
         git add -- src/a.txt
         printf 'unstaged\n' > src/a.txt
         printf 'printf "formatted\\n" > "${1#include=}"\n' > format.sh

         export REAL_GIT=$(command -v git)
         export TEST_REPO=$PWD
         mkdir git-wrapper
         cat > git-wrapper/git <<'EOF'
         #!/bin/bash
         set -eu
         if [[ ! -f "$TEST_REPO/read-entry" ]] &&
            [[ ${*: -5} == 'ls-files --stage -z -- src/a.txt' || ${*: -4} == 'rev-parse --path-format=absolute --git-path index' ]]; then
            # Inject a real Git write after Husky's initial snapshot and before it publishes index changes.
            "$REAL_GIT" "$@" > "$TEST_REPO/read-entry"
            cd "$TEST_REPO"
            printf 'newer staged content\n' > src/a.txt
            "$REAL_GIT" add -- src/a.txt
            printf 'unstaged\n' > src/a.txt
            cat read-entry
         else
            exec "$REAL_GIT" "$@"
         fi
         EOF
         chmod +x git-wrapper/git
         status=0
         PATH="$TEST_REPO/git-wrapper:$PATH" /root/.dotnet/tools/husky run --name check || status=$?
         test -s read-entry || { echo 'The test did not reach the index snapshot'; exit 1; }
         actual=$(git show :src/a.txt)
         test "$actual" = 'newer staged content' || {
            printf 'Expected the newer index entry; got "%s" (Husky exit=%s)\n' "$actual" "$status"
            exit 1
         }
         test "$(cat src/a.txt)" = 'unstaged'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTask_HoldsTheRealIndexLockWhileApplyingItsChanges()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         printf 'staged\n' > src/a.txt
         git add -- src/a.txt
         printf 'unstaged\n' > src/a.txt
         printf 'printf "formatted\\n" > "${1#include=}"\n' > format.sh
         export REAL_GIT=$(command -v git)
         export TEST_REPO=$PWD
         mkdir git-wrapper
         cat > git-wrapper/git <<'EOF'
         #!/bin/bash
         set -eu
         if [[ ${*: -3} == 'update-index -z --index-info' ]]; then
            if env -u GIT_INDEX_FILE "$REAL_GIT" -C "$TEST_REPO" add -- src/a.txt 2> "$TEST_REPO/lock-error"; then
               echo 'A second Git writer acquired the real index' >&2
               exit 1
            fi
            grep -q 'index.lock' "$TEST_REPO/lock-error"
         fi
         exec "$REAL_GIT" "$@"
         EOF
         chmod +x git-wrapper/git
         PATH="$TEST_REPO/git-wrapper:$PATH" /root/.dotnet/tools/husky run --name check
         test -s lock-error
         test "$(git show :src/a.txt)" = 'formatted'
         test "$(cat src/a.txt)" = 'unstaged'
         test ! -e .git/index.lock
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTask_LeavesAssumeUnchangedEntriesOutOfRestaging()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         printf 'staged\n' > src/a.txt
         git add -- src/a.txt
         git update-index --assume-unchanged -- src/a.txt
         printf 'unstaged\n' > src/a.txt
         printf 'printf "formatted\\n" >> "${1#include=}"\n' > format.sh
         /root/.dotnet/tools/husky run --name check
         test "$(git show :src/a.txt)" = 'staged'
         test "$(git ls-files -v -- src/a.txt)" = 'h src/a.txt'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTask_DoesNotOverwriteAChangeToAnIndexFlag()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         printf 'staged\n' > src/a.txt
         git add -- src/a.txt
         printf 'unstaged\n' > src/a.txt
         cat > format.sh <<'EOF'
         printf 'formatted\n' > "${1#include=}"
         git update-index --assume-unchanged -- src/a.txt
         EOF
         if /root/.dotnet/tools/husky run --name check; then exit 1; fi
         test "$(git show :src/a.txt)" = 'staged'
         test "$(git ls-files -v -- src/a.txt)" = 'h src/a.txt'
         test ! -e .git/index.lock
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTask_DoesNotPromoteANewerIntentToAddEntry()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         touch src/a.txt
         git add -- src/a.txt
         printf 'unstaged\n' > src/a.txt
         cat > format.sh <<'EOF'
         printf 'formatted\n' > "${1#include=}"
         git rm -q -f --cached -- src/a.txt
         git add -N -- src/a.txt
         EOF
         if /root/.dotnet/tools/husky run --name check; then exit 1; fi
         test -z "$(git diff --cached --ita-invisible-in-index --name-only)"
         test "$(cat src/a.txt)" = 'unstaged'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTask_DoesNotIntroduceASeparatorInASinglePartialPath()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var setup = Setup.Replace("${staged:;}", "${staged:_}", StringComparison.Ordinal);
      var result = await container.BashAsync(output, setup + "\n" + """
         printf 'staged\n' > src/a.txt
         git add -- src/a.txt
         printf 'unstaged\n' > src/a.txt
         printf 'touch formatter-ran\n' > format.sh
         if /root/.dotnet/tools/husky run --name check; then exit 1; fi
         test ! -e formatter-ran
         test "$(git show :src/a.txt)" = 'staged'
         test "$(cat src/a.txt)" = 'unstaged'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTask_DoesNotStageAWorkingCopyEditMadeDuringANoOpFormatter()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         printf 'staged\n' > src/a.txt
         git add -- src/a.txt
         mkfifo formatter-start editor-done
         cat > format.sh <<'EOF'
         printf 'started\n' > formatter-start
         read -r done < editor-done
         EOF
         (
            read -r started < formatter-start
            printf 'saved by editor\n' > src/a.txt
            printf 'done\n' > editor-done
         ) &
         editor=$!
         timeout 15 /root/.dotnet/tools/husky run --name check || { kill "$editor" 2>/dev/null || true; exit 1; }
         wait "$editor"
         actual=$(git show :src/a.txt)
         test "$actual" = 'staged' || { printf 'The index included the editor write: %s\n' "$actual"; exit 1; }
         test "$(cat src/a.txt)" = 'saved by editor'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTask_UsesTheIndexSelectedByGit()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         printf 'default index\n' > src/a.txt
         git add -- src/a.txt
         alternate=$(printf 'alternate-index\n_')
         alternate=${alternate%_}
         cp .git/index "$alternate"
         printf 'alternate staged\n' > src/a.txt
         GIT_INDEX_FILE="$PWD/$alternate" git add -- src/a.txt
         printf 'unstaged\n' > src/a.txt
         printf 'printf "formatted\\n" > "${1#include=}"\n' > format.sh
         GIT_INDEX_FILE="$PWD/$alternate" /root/.dotnet/tools/husky run --name check
         test "$(git show :src/a.txt)" = 'default index'
         test "$(GIT_INDEX_FILE="$PWD/$alternate" git show :src/a.txt)" = 'formatted'
         test "$(cat src/a.txt)" = 'unstaged'
         test ! -e "$alternate.lock"
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTask_LeavesTheIndexAndWorkingCopyAloneWhenTheFormatterFails()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         printf 'staged\n' > src/a.txt
         git add -- src/a.txt
         printf 'unstaged\n' > src/a.txt
         cat > format.sh <<'EOF'
         printf 'formatted\n' > "${1#include=}"
         exit 1
         EOF
         if /root/.dotnet/tools/husky run --name check; then exit 1; fi
         test "$(git show :src/a.txt)" = 'staged'
         test "$(cat src/a.txt)" = 'unstaged'
         test "$(find src -type f)" = 'src/a.txt'
         test ! -e .git/index.lock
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
