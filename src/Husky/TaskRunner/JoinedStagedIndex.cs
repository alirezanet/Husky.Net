using System.Text;
using CliFx.Exceptions;
using CliWrap;
using CliWrap.Buffered;
using CliWrap.Exceptions;
using Husky.Services.Contracts;
using Husky.Stdout;

namespace Husky.TaskRunner;

internal sealed class JoinedStagedIndex(ICliWrap cli)
{
   private static readonly UTF8Encoding StrictUtf8 = new(false, true);
   private string? _alternateObjectDirectories;
   private string _selectionPrefix = "";
   internal sealed record Entry(string Mode, string ObjectId)
   {
      public bool IsRegular => Mode is "100644" or "100755";
   }

   internal sealed class BatchState
   {
      public Dictionary<string, Entry>? ExpectedEntries { get; set; }
   }

   public async Task<double> Run(JoinedStagedArgumentInfo[] arguments, Func<string, bool> skip, BatchState? batches,
      IReadOnlySet<string> ordinary, bool refreshesIndex, Func<Task<double>> execute)
   {
      var expected = batches?.ExpectedEntries;
      var selected = arguments.SelectMany(arg => arg.Paths).ToArray();
      if (selected.Length == 0 || expected is { Count: 0 })
         return await execute();

      // Resolve relative Git environment paths from the caller's directory, like the staged-file query.
      DirectoryInfo? scratch = null;
      var commandStarted = false;
      double? commandElapsed = null;
      try
      {
         // The parser preserves Git's display convention, including diff.relative; index operations use root-relative names.
         var prefix = await ResolveGitPath("--show-prefix");
         if (prefix.Length > 0 && (await Output(cli.Wrap("git")
               .WithArguments(["config", "--type=bool", "--default=false", "--get", "diff.relative"]))).Trim() == "true")
         {
            _selectionPrefix = prefix;
            var skipRelative = skip;
            skip = path => skipRelative(path[prefix.Length..]);
            ordinary = ordinary.Select(path => prefix + path).ToHashSet(StringComparer.Ordinal);
            selected = selected.Select(path => prefix + path).ToArray();
         }
         var paths = selected.Where(path => (expected?.ContainsKey(path) ?? true)
               && (batches is { ExpectedEntries: null } || !skip(path) || ordinary.Contains(path) || refreshesIndex))
            .ToHashSet(StringComparer.Ordinal);
         if (paths.Count == 0)
            return await RunCommand();

         var index = await ResolveGitPath("--git-path", "index");
         if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GIT_ALTERNATE_OBJECT_DIRECTORIES")))
         {
            // Some Git commands switch to the worktree internally. Let Git resolve its alternates before that switch.
            const string alternateLabel = "alternate: ";
            var report = await Output(cli.Wrap("git").WithArguments(["count-objects", "-v"]));
            _alternateObjectDirectories = string.Join(Path.PathSeparator, report.Split('\n')
               .Where(line => line.StartsWith(alternateLabel, StringComparison.Ordinal))
               .Select(line => line[alternateLabel.Length..].TrimEnd('\r'))
               .Select(path => path.StartsWith('"') ? path : $"\"{path}\""));
         }
         scratch = Directory.CreateTempSubdirectory("husky-index-");
         var snapshot = Path.Combine(scratch.FullName, "index");
         File.Copy(index, snapshot);
         if (OperatingSystem.IsWindows())
            File.SetAttributes(snapshot, File.GetAttributes(snapshot) & ~FileAttributes.ReadOnly);
         return await RunWithSnapshot(index, snapshot, paths, skip, batches, ordinary, refreshesIndex, RunCommand);
      }
      catch (Exception error) when (ordinary.Count > 0 && batches is not null && (!commandStarted || commandElapsed.HasValue)
         && error is IOException or UnauthorizedAccessException or CommandExecutionException or CommandException)
      {
         // Joined bookkeeping must not stop an ordinary batch or promote unknown paths later.
         batches.ExpectedEntries = new Dictionary<string, Entry>(StringComparer.Ordinal);
         "Could not track joined re-staging for this batched task; continuing with ordinary staging only.".Husky(ConsoleColor.Yellow);
         error.Message.LogVerbose();
         return commandElapsed ?? await execute();
      }
      finally
      {
         try { scratch?.Delete(recursive: true); }
         catch (IOException error) { error.Message.LogVerbose(); }
         catch (UnauthorizedAccessException error) { error.Message.LogVerbose(); }
      }

      async Task<double> RunCommand()
      {
         commandStarted = true;
         var elapsed = await execute();
         commandElapsed = elapsed;
         return elapsed;
      }
   }

   private async Task<double> RunWithSnapshot(string index, string pending, HashSet<string> paths,
      Func<string, bool> skip, BatchState? batches, IReadOnlySet<string> ordinary, bool refreshesIndex, Func<Task<double>> execute)
   {
      var expected = batches?.ExpectedEntries;
      var original = await ReadSelected(pending, paths);
      if (expected is not null)
      {
         foreach (var path in paths.Where(path => !skip(path)))
         {
            if (!original.TryGetValue(path, out var current))
               expected.Remove(path); // Independently unstaged or no longer a regular managed entry.
            else if (current != expected[path])
               throw IndexChanged();
         }
      }
      if (original.Count > 0)
      {
         // Reinstall the same entries on the private index to clear their cached size, timestamps and fsmonitor bits.
         // A same-size edit with an unchanged timestamp must not be mistaken for a fully staged file or a no-op.
         await WriteEntries(pending, original);
         var unstaged = await ReadRecords(Git(["diff", "--name-only", "--no-ext-diff", "--no-relative", "--no-renames", "-z"], pending));
         foreach (var path in unstaged)
            original.Remove(path);
      }
      if (batches is { ExpectedEntries: null })
         expected = batches.ExpectedEntries = new Dictionary<string, Entry>(original, StringComparer.Ordinal);
      foreach (var path in original.Keys.Where(skip).ToArray())
         original.Remove(path);

      var elapsed = await execute();
      // Only paths owned by this batch's ordinary arguments can acquire a new baseline from the legacy path.
      // Its --no-partial refresh already owns all staged paths during that invocation.
      if (expected is not null && ordinary.Count > 0)
      {
         var owned = expected.Keys.Where(path => refreshesIndex || ordinary.Contains(path)).ToHashSet(StringComparer.Ordinal);
         if (owned.Count > 0)
         {
            var current = await ReadEntries(index, owned);
            foreach (var path in owned)
            {
               if (current.TryGetValue(path, out var entry))
                  expected[path] = entry;
               else
                  expected.Remove(path);
            }
         }
      }
      if (original.Count > 0)
      {
         // Discard any stat refresh Git may have performed during the pre-task diff.
         await WriteEntries(pending, original);
         var updates = await FormatEntries(pending, original);
         if (updates.Count > 0)
         {
            await Publish(index, original, updates);
            if (expected is not null)
               foreach (var (path, entry) in updates)
                  expected[path] = entry;
         }
      }
      return elapsed;
   }

   private async Task<Dictionary<string, Entry>> FormatEntries(string pending, Dictionary<string, Entry> original)
   {
      // Let Git read only the matched working-copy paths, without taking the active index lock.
      var paths = original.Keys.ToHashSet(StringComparer.Ordinal);
      var add = await WithPaths(Git(
         ["add", "--update", "--ignore-errors", "--pathspec-from-file=-", "--pathspec-file-nul"], pending),
         string.Concat(paths.Select(path => $":(top,literal){path}\0"))).WithValidation(CommandResultValidation.None).ExecuteBufferedAsync();
      if (add.ExitCode != 0)
      {
         if (add.ExitCode != 1)
            throw new CommandException("Git could not re-stage joined files. No joined files were re-staged in this batch.");
         "Git could not add some joined files. Their staged versions were left unchanged.".Husky(ConsoleColor.Yellow);
         add.StandardError.LogVerbose();
      }
      var formatted = await ReadEntries(pending, paths);
      return original.Where(pair => formatted.TryGetValue(pair.Key, out var entry) && entry.IsRegular && entry.ObjectId != pair.Value.ObjectId)
         .ToDictionary(pair => pair.Key, pair => pair.Value with { ObjectId = formatted[pair.Key].ObjectId }, StringComparer.Ordinal);
   }

   private async Task Publish(string index, Dictionary<string, Entry> original,
      Dictionary<string, Entry> updates)
   {
      // The final rename must stay on the index's filesystem; the scratch snapshot need not be there.
      var pending = Path.Combine(Path.GetDirectoryName(index)!, Path.GetRandomFileName());
      var lockFile = index + ".lock";
      using (new FileStream(lockFile, FileMode.CreateNew, FileAccess.Write)) { }
      var published = false;
      try
      {
         // Copy the current index under the lock. Publish only verified content changes, never the `git add` result itself.
         File.Copy(index, pending);
         var paths = updates.Keys.ToHashSet(StringComparer.Ordinal);
         var current = await ReadSelected(pending, paths);
         foreach (var path in paths)
         {
            if (!current.TryGetValue(path, out var entry))
               updates.Remove(path); // Leave independently unstaged and no-longer-managed files alone.
            else if (entry != original[path])
               throw IndexChanged();
         }
         if (updates.Count == 0)
            return;
         await WriteEntries(pending, updates);
         File.Move(pending, lockFile, overwrite: true);
         File.Move(lockFile, index, overwrite: true);
         published = true;
      }
      finally
      {
         if (!published)
            File.Delete(lockFile);
         File.Delete(pending);
      }
   }

   private Task<BufferedCommandResult> WriteEntries(string index, Dictionary<string, Entry> entries)
   {
      var records = string.Concat(entries.Select(pair => $"{pair.Value.Mode} {pair.Value.ObjectId}\t{pair.Key}\0"));
      return WithPaths(Git(["update-index", "-z", "--index-info"], index), records).ExecuteBufferedAsync();
   }

   private static CommandException IndexChanged() =>
      new("The Git index changed while the task was running. The current batch was not re-staged; retry the task.");

   private async Task<Dictionary<string, Entry>> ReadSelected(string index, HashSet<string> paths)
   {
      // Match the staged-file query's A/M selection, including Git's configured rename detection.
      var scope = _selectionPrefix.Length == 0 ? "--no-relative" : $"--relative={_selectionPrefix}";
      var staged = (await ReadRecords(Git(["diff", "--cached", "--name-only", "--diff-filter=AM",
         scope, "--no-ext-diff", "--ita-invisible-in-index", "-z"], index)))
         .Select(path => _selectionPrefix + path).ToHashSet(StringComparer.Ordinal);
      return (await ReadEntries(index, paths)).Where(pair => staged.Contains(pair.Key) && pair.Value.IsRegular)
         .ToDictionary(StringComparer.Ordinal);
   }

   private async Task<Dictionary<string, Entry>> ReadEntries(string index, HashSet<string> paths)
   {
      var output = await ReadRecords(Git(["ls-files", "-v", "--stage", "--full-name", "-z", "--", ":/"], index));
      var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
      foreach (var line in output)
      {
         var tab = line.IndexOf('\t');
         if (tab < 2 || !line.StartsWith("H ", StringComparison.Ordinal))
            continue; // Ignore skip-worktree and assume-unchanged entries.
         var path = line[(tab + 1)..];
         if (!paths.Contains(path))
            continue;
         var fields = line[2..tab].Split(' ');
         if (fields.Length == 3 && fields[2] == "0")
            entries.Add(path, new Entry(fields[0], fields[1]));
      }
      return entries;
   }

   // Preserve the stored flags: ignoreStat would set assume-unchanged and sparse checkout can clear skip-worktree.
   // Stay in the caller's directory so Git resolves all relative repository and object-store settings as usual.
   private Command Git(string[] arguments, string index) => cli.Wrap("git")
      .WithArguments(["-c", "core.ignoreStat=false", "-c", "core.sparseCheckout=false", ..arguments])
      .WithEnvironmentVariables(env =>
      {
         env.Set("GIT_INDEX_FILE", index);
         if (_alternateObjectDirectories is not null)
            env.Set("GIT_ALTERNATE_OBJECT_DIRECTORIES", _alternateObjectDirectories);
         env.Set("GIT_LITERAL_PATHSPECS", null);
         env.Set("GIT_GLOB_PATHSPECS", null);
         env.Set("GIT_NOGLOB_PATHSPECS", null);
         env.Set("GIT_ICASE_PATHSPECS", null);
      });

   private async Task<string> ResolveGitPath(params string[] args)
   {
      var output = await Output(cli.Wrap("git").WithArguments(["rev-parse", "--path-format=absolute", ..args]));
      if (!output.EndsWith('\n'))
         throw new CommandException("Git did not return the requested repository path.");
      return OperatingSystem.IsWindows() && output.EndsWith("\r\n", StringComparison.Ordinal) ? output[..^2] : output[..^1];
   }

   private static Command WithPaths(Command command, string input) => command.WithStandardInputPipe(PipeSource.FromString(input, Encoding.UTF8));

   private static async Task<List<string>> ReadRecords(Command command)
   {
      using var output = new MemoryStream();
      await (command | output).ExecuteAsync();
      var bytes = output.GetBuffer();
      var count = (int)output.Length;
      var records = new List<string>();
      for (var start = 0; start < count;)
      {
         var end = Array.IndexOf(bytes, (byte)0, start, count - start);
         if (end < 0)
            break;
         try { records.Add(StrictUtf8.GetString(bytes, start, end - start)); }
         catch (DecoderFallbackException) { /* Do not map an invalid byte sequence onto a different filename. */ }
         start = end + 1;
      }
      return records;
   }

   private static async Task<string> Output(Command command) => (await command.ExecuteBufferedAsync()).StandardOutput;
}
