using HuskyIntegrationTests.Utilities;

namespace HuskyIntegrationTests;

public class JoinedRestagingTests(ITestOutputHelper output)
{
   private const string Setup = """
      set -eu
      repo=$(mktemp -d)
      cd "$repo"
      git init -q --template=
      git config user.name Fixture
      git config user.email fixture@example.test
      git config core.autocrlf false
      git config core.hooksPath .husky
      mkdir -p .husky src docs
      printf 'base\n' > src/full.txt
      printf 'base\n' > src/partial.txt
      printf 'base\n' > src/excluded.txt
      printf 'base\n' > src/unstaged.txt
      printf 'base\n' > docs/outside.txt
      git add -- src docs
      git commit --no-verify -qm baseline
      for f in src/full.txt src/partial.txt src/excluded.txt docs/outside.txt; do printf 'selected revision\n' > "$f"; git add -- "$f"; done
      printf 'existing unstaged edit\n' >> src/partial.txt
      printf '%s\n' '{"tasks":[{"name":"check","command":"bash","include":["src/*.txt"],"exclude":["src/excluded.txt"],"args":["format.sh","include=${staged:;}"]}]}' > .husky/task-runner.json
      """;

   [Fact]
   public async Task JoinedTaskRestagesOnlyInitiallyFullyStagedMatches()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         cat > format.sh <<'EOF'
         set -eu
         test "$#" -eq 1
         test "$1" = 'include=src/full.txt;src/partial.txt' || test "$1" = 'include=src/partial.txt;src/full.txt'
         for f in src/*.txt docs/*.txt; do printf 'formatted\n' >> "$f"; done
         EOF
         printf '#!/bin/sh\nexec /root/.dotnet/tools/husky run --name check\n' > .husky/pre-commit
         chmod +x .husky/pre-commit
         git commit -qm formatted
         printf 'selected revision\nformatted\n' > expected
         git show HEAD:src/full.txt | cmp expected -
         test "$(git show HEAD:src/partial.txt)" = 'selected revision'
         grep -q '^existing unstaged edit$' src/partial.txt
         grep -q '^formatted$' src/partial.txt
         test "$(git show HEAD:src/excluded.txt)" = 'selected revision'
         test "$(git show HEAD:docs/outside.txt)" = 'selected revision'
         test "$(git show HEAD:src/unstaged.txt)" = 'base'
         for f in src/excluded.txt docs/outside.txt src/unstaged.txt; do grep -q '^formatted$' "$f"; done
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTaskAcceptsWorkingCopyChangesForFullyStagedMatchesOnly()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         mkfifo start done
         cat > format.sh <<'EOF'
         printf 'start\n' > start
         read -r done < done
         EOF
         (read -r start < start; printf 'editor save\n' > src/full.txt; printf 'editor save\n' > src/excluded.txt; printf 'done\n' > done) &
         editor=$!
         timeout 20 /root/.dotnet/tools/husky run --name check || { kill "$editor" 2>/dev/null || true; exit 1; }
         wait "$editor"
         test "$(git show :src/full.txt)" = 'editor save'
         test "$(git show :src/excluded.txt)" = 'selected revision'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Theory]
   [InlineData(":")]
   [InlineData("mkfifo src/full.txt")]
   [InlineData("ln -s excluded.txt src/full.txt")]
   [InlineData("mkdir src/full.txt; printf 'child\\n' > src/full.txt/child.txt")]
   public async Task JoinedTaskSkipsMissingOrNonRegularFileAndRestagesOtherMatches(string replacement)
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + $$"""
         git restore --worktree -- src/partial.txt
         cat > format.sh <<'EOF'
         set -eu
         rm src/full.txt
         {{replacement}}
         printf 'formatted second file\n' > src/partial.txt
         EOF
         timeout 20 /root/.dotnet/tools/husky run --name check
         test "$(git show :src/full.txt)" = 'selected revision'
         test "$(git show :src/partial.txt)" = 'formatted second file'
         test -z "$(git ls-files -- src/full.txt/child.txt)"
         test ! -e .git/index.lock
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTaskRestagesContentWithoutChangingIndexMode()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         git config core.fileMode true
         cat > format.sh <<'EOF'
         set -eu
         chmod +x src/full.txt src/excluded.txt
         printf 'formatted\n' > src/full.txt
         EOF
         /root/.dotnet/tools/husky run --name check
         test "$(git show :src/full.txt)" = 'formatted'
         test "$(git ls-files --stage -- src/full.txt | cut -d ' ' -f1)" = 100644
         test "$(git ls-files --stage -- src/excluded.txt | cut -d ' ' -f1)" = 100644
         test -x src/full.txt && test -x src/excluded.txt
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTaskDoesNotRestageAfterFailure()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         cat > format.sh <<'EOF'
         printf 'formatted\n' > src/full.txt
         exit 9
         EOF
         if /root/.dotnet/tools/husky run --name check; then exit 1; fi
         test "$(git show :src/full.txt)" = 'selected revision'
         test "$(cat src/full.txt)" = 'formatted'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Theory]
   [InlineData(false)]
   [InlineData(true)]
   public async Task JoinedTaskUsesRelativeAlternateIndexFromInvocationDirectory(bool explicitGitPaths)
   {
      var setup = explicitGitPaths ? "export GIT_DIR=../.git GIT_WORK_TREE=..;" : ":;";
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + $$"""
         mkdir launch
         cp .git/index alternate-index
         cp .git/index launch/alternate-index
         printf 'printf "formatted\\n" > src/full.txt\n' > format.sh
         active=$(cd launch; {{setup}} GIT_INDEX_FILE=alternate-index git rev-parse --path-format=absolute --git-path index)
         (cd launch; {{setup}} GIT_INDEX_FILE=alternate-index /root/.dotnet/tools/husky run --name check)
         for candidate in "$repo/alternate-index" "$repo/launch/alternate-index"; do
            expected='selected revision'
            if [ "$candidate" = "$active" ]; then expected='formatted'; fi
            test "$(GIT_INDEX_FILE="$candidate" git show :src/full.txt)" = "$expected"
         done
         test "$(GIT_INDEX_FILE="$active" git show :src/full.txt)" = 'formatted'
         test "$(git show :src/full.txt)" = 'selected revision'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTaskRespectsCallersRelativeAlternateObjectStore()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         launch=$(mktemp -d)
         mv .git/objects "$launch/objects"
         mkdir .git/objects
         printf 'printf "formatted\\n" > src/full.txt\n' > format.sh
         cd "$launch"
         export GIT_DIR="$repo/.git" GIT_WORK_TREE="$repo" GIT_ALTERNATE_OBJECT_DIRECTORIES=objects
         test "$(git show :src/full.txt)" = 'selected revision'
         /root/.dotnet/tools/husky run --name check
         test "$(git show :src/full.txt)" = 'formatted'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTaskPublishesBlobsToTheCallersRelativeObjectDirectory()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         launch=$(mktemp -d)
         mv .git/objects "$launch/objects"
         printf 'printf "formatted\\n" > src/full.txt\n' > format.sh
         cd "$launch"
         export GIT_DIR="$repo/.git" GIT_WORK_TREE="$repo" GIT_OBJECT_DIRECTORY=objects
         test "$(git show :src/full.txt)" = 'selected revision'
         /root/.dotnet/tools/husky run --name check
         test "$(git show :src/full.txt)" = 'formatted'
         test ! -e "$repo/objects"
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTaskPublishesThroughASymlinkedAlternateIndex()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         cp .git/index target-index
         ln -s target-index link-index
         printf 'printf "formatted\\n" > src/full.txt\n' > format.sh
         GIT_INDEX_FILE="$repo/link-index" /root/.dotnet/tools/husky run --name check
         test -L link-index
         test "$(GIT_INDEX_FILE="$repo/target-index" git show :src/full.txt)" = 'formatted'
         test "$(git show :src/full.txt)" = 'selected revision'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTaskPreservesGitRelativeRenameSelection()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         mkdir launch
         git restore --source=HEAD --staged --worktree -- docs/outside.txt
         git mv docs/outside.txt launch/outside.txt
         git config diff.relative true
         printf '%s\n' '{"tasks":[{"name":"check","command":"bash","args":["format.sh","include=${staged:;}"]}]}' > .husky/task-runner.json
         cat > format.sh <<'EOF'
         set -eu
         test "$1" = 'include=outside.txt'
         printf 'formatted\n' > launch/outside.txt
         EOF
         (cd launch; /root/.dotnet/tools/husky run --name check)
         test "$(git show :launch/outside.txt)" = 'formatted'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTaskDoesNotConfuseSameNamedFilesWhenGitUsesRelativeDiffs()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         mkdir launch
         printf 'root staged\n' > same.txt
         printf 'nested staged\n' > launch/same.txt
         git add -- same.txt launch/same.txt
         git config diff.relative true
         printf '%s\n' '{"tasks":[{"name":"check","command":"bash","args":["format.sh","include=${staged:;}"]}]}' > .husky/task-runner.json
         cat > format.sh <<'EOF'
         set -eu
         test "$1" = 'include=same.txt'
         printf 'root editor save\n' > same.txt
         printf 'nested formatted\n' > launch/same.txt
         EOF
         (cd launch; /root/.dotnet/tools/husky run --name check)
         test "$(git show :same.txt)" = 'root staged'
         test "$(git show :launch/same.txt)" = 'nested formatted'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTaskRestagesWhenToolSwitchesFromConfiguredCwdToRepositoryRoot()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         mkdir tools
         sed -i 's/"command":"bash"/"command":"bash","cwd":"tools"/' .husky/task-runner.json
         cat > tools/format.sh <<'EOF'
         set -eu
         cd ..
         case "$1" in *src/full.txt*) printf 'formatted\n' > src/full.txt ;; *) exit 3 ;; esac
         EOF
         /root/.dotnet/tools/husky run --name check
         test "$(git show :src/full.txt)" = 'formatted'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTaskDoesNotConfuseATrailingSpaceWithAStagedRename()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, """
         set -eu
         git init -q --template=
         git config user.name Fixture
         git config user.email fixture@example.test
         git config core.hooksPath .husky
         git config diff.renames true
         mkdir .husky
         printf 'renamed baseline\n' > old.txt
         git add -- old.txt
         git commit --no-verify -qm baseline
         git mv old.txt report.txt
         printf 'staged addition\n' > 'report.txt '
         git add -- 'report.txt '
         printf '%s\n' '{"tasks":[{"name":"check","command":"bash","args":["format.sh","include=${staged:;}"]}]}' > .husky/task-runner.json
         cat > format.sh <<'EOF'
         set -eu
         test "$1" = 'include=report.txt'
         printf 'not selected\n' > report.txt
         EOF
         /root/.dotnet/tools/husky run --name check
         test "$(git show ':report.txt ')" = 'staged addition'
         test "$(git show :report.txt)" = 'renamed baseline'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTaskRestagesQuotedGitPathsWithoutChangingExistingArguments()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         git config core.quotePath true
         name='src/café.txt'
         printf 'staged utf8\n' > "$name"
         git add -- "$name"
         printf '%s\n' '{"tasks":[{"name":"check","command":"bash","args":["format.sh","include=${staged:;}"]}]}' > .husky/task-runner.json
         cat > format.sh <<'EOF'
         set -eu
         case "$1" in *'"src/caf\303\251.txt"'*) printf 'formatted\n' > src/café.txt ;; *) exit 3 ;; esac
         EOF
         /root/.dotnet/tools/husky run --name check
         test "$(git show ":$name")" = 'formatted'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTaskLeavesUnrepresentablePathsAloneWithoutBlockingOtherMatches()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         git config core.quotePath true
         bad=$(printf 'src/name\377.txt')
         printf 'staged byte name\n' > "$bad"
         git add -- "$bad"
         printf '%s\n' '{"tasks":[{"name":"check","command":"bash","args":["format.sh","include=${staged:;}"]}]}' > .husky/task-runner.json
         cat > format.sh <<'EOF'
         bad=$(printf 'src/name\377.txt')
         printf 'not re-staged\n' > "$bad"
         printf 'formatted\n' > src/full.txt
         EOF
         /root/.dotnet/tools/husky run --name check
         test "$(git show ":$bad")" = 'staged byte name'
         test "$(git show :src/full.txt)" = 'formatted'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTaskRestagesValidUtf8NamesContainingTheReplacementCharacter()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         git config core.quotePath false
         name='src/name�.txt'
         printf 'staged utf8\n' > "$name"
         git add -- "$name"
         cat > format.sh <<'EOF'
         set -eu
         case "$1" in *src/name�.txt*) printf 'formatted\n' > src/name�.txt ;; *) exit 3 ;; esac
         EOF
         /root/.dotnet/tools/husky run --name check
         test "$(git show ":$name")" = 'formatted'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Theory]
   [InlineData(true)]
   [InlineData(false)]
   public async Task JoinedTaskUsesFileContentsWhenGitStatCacheLooksClean(bool beforeTask)
   {
      var action = beforeTask ? "printf 'SELECTED REVISION\\n' > src/full.txt; touch -r stamp src/full.txt" : ":";
      var format = beforeTask ? "printf 'formatted alongside an unstaged edit\\n' >> src/full.txt" :
         "printf 'SELECTED REVISION\\n' > src/full.txt; touch -r stamp src/full.txt";
      var expected = beforeTask ? "selected revision" : "SELECTED REVISION";
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + $$"""
         git config core.trustctime false
         git config core.checkStat minimal
         touch -t 200001010000 src/full.txt
         git add -- src/full.txt
         touch -r src/full.txt stamp
         {{action}}
         git diff --quiet -- src/full.txt
         cat > format.sh <<'EOF'
         {{format}}
         EOF
         /root/.dotnet/tools/husky run --name check
         test "$(git show :src/full.txt)" = '{{expected}}'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTaskDoesNotRestageTheSourceOfAnUnstagedRename()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         git config diff.renames true
         mv src/full.txt src/renamed.txt
         git add -N -- src/renamed.txt
         test "$(git diff --name-status -- src/full.txt src/renamed.txt)" = "$(printf 'R100\tsrc/full.txt\tsrc/renamed.txt')"
         printf 'printf "recreated\\n" > src/full.txt\n' > format.sh
         /root/.dotnet/tools/husky run --name check
         test "$(git show :src/full.txt)" = 'selected revision'
         test "$(cat src/full.txt)" = 'recreated'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTaskRespectsExistingAssumeUnchangedFlagsWithIgnoreStatEnabled()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         git restore --worktree -- src/partial.txt
         git update-index --assume-unchanged -- src/partial.txt
         git config core.ignoreStat true
         cat > format.sh <<'EOF'
         printf 'formatted\n' > src/full.txt
         printf 'not managed\n' > src/partial.txt
         EOF
         /root/.dotnet/tools/husky run --name check
         test "$(git show :src/full.txt)" = 'formatted'
         test "$(git show :src/partial.txt)" = 'selected revision'
         test "$(git ls-files -v -- src/full.txt src/partial.txt)" = "$(printf 'H src/full.txt\nh src/partial.txt')"
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTaskPreservesStoredSkipWorktreeFlagsInSparseCheckouts()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         git restore --worktree -- src/partial.txt
         git sparse-checkout set --cone src docs
         git update-index --skip-worktree -- src/partial.txt
         cat > format.sh <<'EOF'
         printf 'formatted\n' > src/full.txt
         printf 'not managed\n' > src/partial.txt
         EOF
         /root/.dotnet/tools/husky run --name check
         test "$(git show :src/full.txt)" = 'formatted'
         test "$(git show :src/partial.txt)" = 'selected revision'
         test "$(git -c core.sparseCheckout=false ls-files -v -- src/full.txt src/partial.txt)" = "$(printf 'H src/full.txt\nS src/partial.txt')"
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTaskNoOpDoesNotNeedAnIndexWriteLock()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         cat > format.sh <<'EOF'
         printf 'another Git writer\n' > .git/index.lock
         EOF
         /root/.dotnet/tools/husky run --name check
         test "$(cat .git/index.lock)" = 'another Git writer'
         test "$(git show :src/full.txt)" = 'selected revision'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTaskNoOpWorksWithAReadOnlyIndexDirectory()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         printf 'printf "ran\\n" > formatter-ran\n' > format.sh
         chown -R nobody "$repo"
         chmod -R a-w .git
         chmod o+x /root
         runuser -u nobody -- /root/.dotnet/tools/husky run --name check
         test "$(cat formatter-ran)" = 'ran'
         test "$(git -c safe.directory="$repo" show :src/full.txt)" = 'selected revision'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTaskRestagesOneMatchWhenAnotherMatchIsIndependentlyUnstaged()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         git restore --worktree -- src/partial.txt
         cat > format.sh <<'EOF'
         set -eu
         git restore --staged -- src/full.txt
         printf 'left unstaged\n' > src/full.txt
         printf 'formatted second file\n' > src/partial.txt
         EOF
         /root/.dotnet/tools/husky run --name check
         test "$(git show :src/full.txt)" = 'base'
         test "$(cat src/full.txt)" = 'left unstaged'
         test "$(git show :src/partial.txt)" = 'formatted second file'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTaskRestagesWithAnInheritedGlobPathspecMode()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         printf 'printf "formatted\\n" > src/full.txt\n' > format.sh
         GIT_GLOB_PATHSPECS=1 /root/.dotnet/tools/husky run --name check
         test "$(git show :src/full.txt)" = 'formatted'
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }

   [Fact]
   public async Task JoinedTaskDoesNotOverwriteNewerStaging()
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + """
         cat > format.sh <<'EOF'
         printf 'separately staged\n' > src/full.txt
         git add -- src/full.txt
         printf 'worktree only\n' > src/full.txt
         EOF
         if /root/.dotnet/tools/husky run --name check; then exit 1; fi
         test "$(git show :src/full.txt)" = 'separately staged'
         test "$(cat src/full.txt)" = 'worktree only'
         test ! -e .git/index.lock
         """);
      Assert.True(result.ExitCode == 0, result.Stdout + result.Stderr);
   }
}
