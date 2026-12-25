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
   [InlineData("mkfifo src/full.txt", false)]
   [InlineData("ln -s excluded.txt src/full.txt", true)]
   [InlineData("mkdir src/full.txt; printf 'child\\n' > src/full.txt/child.txt", true)]
   public async Task JoinedTaskDoesNotStageNonRegularReplacements(string replacement, bool succeeds)
   {
      await using var container = await DockerHelper.StartContainerAsync();
      var result = await container.BashAsync(output, Setup + "\n" + $$"""
         cat > format.sh <<'EOF'
         set -eu
         rm src/full.txt
         {{replacement}}
         EOF
         status=0
         timeout 20 /root/.dotnet/tools/husky run --name check || status=$?
         {{(succeeds ? "test \"$status\" -eq 0" : "test \"$status\" -ne 0 && test \"$status\" -ne 124")}}
         test "$(git show :src/full.txt)" = 'selected revision'
         test -z "$(git ls-files -- src/full.txt/child.txt)"
         test ! -e .git/index.lock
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
