using System.Text;
using CliFx.Exceptions;
using CliWrap;
using CliWrap.Buffered;
using Husky.Services.Contracts;

namespace Husky.TaskRunner;

internal sealed class JoinedStagedIndex(ICliWrap cli, IGit git)
{
   private record Entry(string Mode, string ObjectId)
   {
      public bool IsRegular => Mode is "100644" or "100755";
   }

   public async Task<double> Run(JoinedStagedArgumentInfo[] arguments, IReadOnlySet<string> ordinaryPaths,
      string cwd, Func<Task<double>> execute)
   {
      var root = await git.GetGitPathAsync();
      // Repo-relative joined operands are passed verbatim. From another cwd they do not name these files.
      var paths = arguments.Where(arg => arg.PathMode == PathModes.Absolute || Path.GetRelativePath(root, cwd) == ".")
         .SelectMany(arg => arg.Paths).Except(ordinaryPaths).ToHashSet(StringComparer.Ordinal);
      if (paths.Count == 0)
         return await execute();

      var indexOutput = await Output(Git(root, ["rev-parse", "--path-format=absolute", "--git-path", "index"]));
      if (!indexOutput.EndsWith('\n'))
         throw new CommandException("Git did not return the path to its index.");
      var index = indexOutput[..^1];
      if (OperatingSystem.IsWindows() && index.EndsWith('\r'))
         index = index[..^1];

      var original = await ReadSelected(root, index, paths);
      var unstaged = await Output(Git(root, ["diff", "--name-only", "--no-ext-diff", "--no-relative", "-z"], index));
      foreach (var path in unstaged.Split('\0'))
         original.Remove(path);

      var elapsed = await execute();
      if (original.Count > 0)
         await Restage(root, index, original);
      return elapsed;
   }

   private async Task Restage(string root, string index, Dictionary<string, Entry> original)
   {
      var lockFile = index + ".lock";
      var pending = Path.Combine(Path.GetDirectoryName(index)!, Path.GetRandomFileName());
      using (new FileStream(lockFile, FileMode.CreateNew, FileAccess.Write)) { }
      var published = false;
      try
      {
         // Git handles file types, path spelling and clean filters on a private copy of the active index.
         File.Copy(index, pending);
         var paths = original.Keys.ToHashSet(StringComparer.Ordinal);
         var current = await ReadSelected(root, pending, paths);
         if (original.Any(pair => !current.TryGetValue(pair.Key, out var entry) || entry != pair.Value))
            throw new CommandException("The Git index changed while the task was running. No joined files were re-staged; retry the task.");

         await WithPaths(Git(root, ["--literal-pathspecs", "add", "--update", "--pathspec-from-file=-", "--pathspec-file-nul"], pending),
            string.Join('\0', paths) + '\0').ExecuteBufferedAsync();
         var formatted = await ReadEntries(root, pending, paths);
         var restore = new StringBuilder();
         var changed = false;
         foreach (var (path, old) in original)
         {
            // Re-stage content changes only, not removals, symlink replacements or executable-bit changes.
            var objectId = formatted.TryGetValue(path, out var entry) && entry.IsRegular ? entry.ObjectId : old.ObjectId;
            if (entry != new Entry(old.Mode, objectId))
               restore.Append($"{old.Mode} {objectId}\t{path}\0");
            changed |= objectId != old.ObjectId;
         }
         if (!changed)
            return;
         if (restore.Length > 0)
            await WithPaths(Git(root, ["update-index", "-z", "--index-info"], pending), restore.ToString()).ExecuteBufferedAsync();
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

   private async Task<Dictionary<string, Entry>> ReadSelected(string root, string index, HashSet<string> paths)
   {
      var staged = (await Output(Git(root, ["diff", "--cached", "--name-only", "--diff-filter=AM", "--no-renames",
         "--no-relative", "--no-ext-diff", "--ita-invisible-in-index", "-z"], index))).Split('\0').ToHashSet(StringComparer.Ordinal);
      return (await ReadEntries(root, index, paths)).Where(pair => staged.Contains(pair.Key) && pair.Value.IsRegular)
         .ToDictionary(StringComparer.Ordinal);
   }

   private async Task<Dictionary<string, Entry>> ReadEntries(string root, string index, HashSet<string> paths)
   {
      var output = await Output(Git(root, ["ls-files", "-v", "--stage", "--full-name", "-z"], index));
      var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
      foreach (var line in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
      {
         var tab = line.IndexOf('\t');
         if (tab < 2 || !line.StartsWith("H ", StringComparison.Ordinal))
            continue; // Ignore skip-worktree and assume-unchanged entries.
         var path = line[(tab + 1)..];
         if (!paths.Contains(path) || path.Contains('\uFFFD'))
            continue;
         var fields = line[2..tab].Split(' ');
         if (fields.Length == 3 && fields[2] == "0")
            entries.Add(path, new Entry(fields[0], fields[1]));
      }
      return entries;
   }

   private Command Git(string root, string[] arguments, string? index = null)
   {
      var command = cli.Wrap("git").WithArguments(["-C", root, ..arguments]);
      return index is null ? command : command.WithEnvironmentVariables(env => env.Set("GIT_INDEX_FILE", index));
   }

   private static Command WithPaths(Command command, string input) => command.WithStandardInputPipe(PipeSource.FromString(input, Encoding.UTF8));

   private static async Task<string> Output(Command command) => (await command.ExecuteBufferedAsync()).StandardOutput;
}
