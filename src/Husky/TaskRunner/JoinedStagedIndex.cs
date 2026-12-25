using System.IO.Abstractions;
using System.Security.Cryptography;
using System.Text;
using CliFx.Exceptions;
using CliWrap;
using CliWrap.Buffered;
using Husky.Services.Contracts;
using Husky.Utils;

namespace Husky.TaskRunner;

// Keep the joined-argument fix separate from the existing plain ${staged} path.
internal sealed class JoinedStagedIndex(ICliWrap cli, IGit git, IFileSystem fileSystem, TaskInfo task)
{
   private record Entry(string Mode, string ObjectId);
   private record FileToStage(string Path, Entry Original, string FormatterPath, byte[]? InitialContent);
   private record Update(string Path, Entry Original, string ObjectId);

   public async Task<double> Execute(Func<Task<double>> execute)
   {
      var root = await git.GetGitPathAsync();
      var ordinaryPaths = task.OrdinaryStagedPaths ?? task.ArgumentInfo.OfType<FileArgumentInfo>()
         .Where(file => file.ArgumentTypes == ArgumentTypes.StagedFile).Select(file => file.RelativePath).ToHashSet();
      var joinedFiles = task.ArgumentInfo.OfType<JoinedStagedArgumentInfo>().SelectMany(arg => arg.Files)
         .Where(file => !ordinaryPaths.Contains(file.RelativePath)).DistinctBy(file => file.RelativePath).ToArray();
      if (joinedFiles.Length == 0)
         return await execute();

      var index = await ReadIndex(root);
      var modified = task.NoPartial ? [] : (await GitOutput(root, ["diff", "--name-only", "--no-ext-diff", "--no-relative", "-z"])).Split('\0');
      var partialPaths = modified.ToHashSet(StringComparer.Ordinal);
      var files = new Dictionary<string, FileToStage>(StringComparer.Ordinal);
      using var temps = new DisposableScope(() => { });
      foreach (var file in joinedFiles)
      {
         var path = file.RelativePath;
         if (!index.TryGetValue(path, out var entry) || entry.Mode is not ("100644" or "100755"))
            continue;
         var absolute = Path.GetFullPath(path, root);
         // A repo-relative argument with a custom cwd may refer to a different file. Do not stage it.
         if (Path.GetFullPath(file.Argument, task.WorkingDirectory) != absolute || !IsRegularWorktreePath(root, path))
            continue;
         if (!partialPaths.Contains(path))
         {
            files.Add(path, new FileToStage(path, entry, absolute, null));
            continue;
         }

         var temp = new TemporaryFile(fileSystem, new FileArgumentInfo(ArgumentTypes.StagedFile, PathModes.Absolute, path, absolute));
         await using (var output = fileSystem.FileStream.New(temp, FileMode.CreateNew, FileAccess.Write))
         {
            temps.Using(temp);
            await (GitCommand(root, ["cat-file", "--filters", $"--path={path}", entry.ObjectId]) | output).ExecuteAsync();
         }
         files.Add(path, new FileToStage(path, entry, temp, HashFile(temp)));
      }

      var originalArguments = task.Arguments;
      double elapsed;
      try
      {
         task.Arguments = task.ArgumentInfo.Select((arg, i) => arg is JoinedStagedArgumentInfo joined
            ? joined.WithPaths(file => files.TryGetValue(file.RelativePath, out var item) && item.InitialContent is not null
               ? file.PathMode == PathModes.Absolute ? item.FormatterPath : Path.GetRelativePath(task.WorkingDirectory, item.FormatterPath)
               : file.Argument)
            : originalArguments[i]).ToArray();
         if (OperatingSystem.IsWindows()
             && (long)cli.Wrap(task.Command).WithArguments(task.Arguments).Arguments.Length + task.Command.Length + 4 > 32767)
            throw new CommandException("A joined staged argument exceeds the Windows command-line limit. Stage fewer files or use separate arguments.");
         elapsed = await execute();
      }
      finally
      {
         task.Arguments = originalArguments;
      }

      var updates = new List<Update>();
      foreach (var file in files.Values)
      {
         var path = Path.GetRelativePath(root, file.FormatterPath).Replace(Path.DirectorySeparatorChar, '/');
         if (!IsRegularWorktreePath(root, path))
            continue; // Do not turn removals or non-regular replacements into index changes.
         if (file.InitialContent is not null && HashFile(file.FormatterPath).AsSpan().SequenceEqual(file.InitialContent))
            continue;
         var hash = (await GitOutput(root, ["hash-object", "-w", $"--path={file.Path}", "--", file.FormatterPath])).Trim();
         if (hash.Length != file.Original.ObjectId.Length || !hash.All(Uri.IsHexDigit))
            throw new CommandException("Git did not return the formatted file's object ID.");
         if (hash != file.Original.ObjectId)
            updates.Add(new Update(file.Path, file.Original, hash));
      }
      if (updates.Count > 0)
         await ApplyUpdates(root, updates);
      return elapsed;
   }

   private async Task ApplyUpdates(string root, List<Update> updates)
   {
      // Resolve Git's actual index, including linked worktrees and GIT_INDEX_FILE during a hook.
      var indexOutput = await GitOutput(root, ["rev-parse", "--path-format=absolute", "--git-path", "index"]);
      if (!indexOutput.EndsWith('\n'))
         throw new CommandException("Git did not return the path to its index.");
      var index = indexOutput[..^1]; // Remove the output terminator, not a trailing newline in a POSIX filename.
      if (OperatingSystem.IsWindows() && index.EndsWith('\r'))
         index = index[..^1];
      var lockFile = index + ".lock";
      var pendingIndex = Path.Combine(Path.GetDirectoryName(index)!, Path.GetRandomFileName());
      using (new FileStream(lockFile, FileMode.CreateNew, FileAccess.Write)) { }
      var published = false;
      try
      {
         // Git cannot write an index we already locked. Let it update a private copy under the same lock.
         File.Copy(index, pendingIndex);
         var currentEntries = await ReadIndex(root, pendingIndex);
         // An intent-to-add placeholder may have the same object ID as a genuinely staged empty file.
         var stillStaged = (await GitOutput(root,
            ["diff", "--cached", "--name-only", "--no-renames", "--no-relative", "--no-ext-diff", "--ita-invisible-in-index", "-z"],
            pendingIndex)).Split('\0').ToHashSet(StringComparer.Ordinal);
         if (updates.Any(update => !stillStaged.Contains(update.Path)
               || !currentEntries.TryGetValue(update.Path, out var current) || current != update.Original))
            throw new CommandException("The Git index changed while the formatter was running. No joined files were re-staged; retry the task.");
         var records = string.Concat(updates.Select(update => $"{update.Original.Mode} {update.ObjectId}\t{update.Path}\0"));
         await GitCommand(root, ["update-index", "-z", "--index-info"], pendingIndex)
            .WithStandardInputPipe(PipeSource.FromString(records, Encoding.UTF8)).ExecuteBufferedAsync();
         File.Move(pendingIndex, lockFile, overwrite: true);
         File.Move(lockFile, index, overwrite: true);
         published = true;
      }
      finally
      {
         if (!published)
            File.Delete(lockFile);
         File.Delete(pendingIndex);
      }
   }

   private async Task<Dictionary<string, Entry>> ReadIndex(string root, string? index = null)
   {
      var output = await GitOutput(root, ["ls-files", "-v", "--stage", "--full-name", "-z"], index);
      var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
      foreach (var line in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
      {
         var tab = line.IndexOf('\t');
         // Only H denotes a normal cached entry; leave assume-unchanged and skip-worktree entries alone.
         if (tab < 2 || !line.StartsWith("H ", StringComparison.Ordinal))
            continue;
         var fields = line[2..tab].Split(' ');
         var path = line[(tab + 1)..];
         // Buffered decoding may replace unrepresentable bytes. Never use a potentially aliased name.
         if (fields.Length == 3 && fields[2] == "0" && !path.Contains('\uFFFD'))
            entries.Add(path, new Entry(fields[0], fields[1]));
      }
      return entries;
   }

   private static bool IsRegularWorktreePath(string root, string path)
   {
      // Never use a path that .NET normalizes to another entry, or follow a replaced link when hashing.
      var segments = path.Split('/');
      var parent = root;
      for (var i = 0; i < segments.Length; i++)
      {
         var name = segments[i];
         if (name.Length == 0 || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return false;
         var fullPath = Path.Combine(parent, name);
         if (i == segments.Length - 1 ? !File.Exists(fullPath) : !Directory.Exists(fullPath))
            return false;
         if ((File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
            return false;
         if ((OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) && !HasExactName(parent, name))
            return false;
         parent = fullPath;
      }
      return true;
   }

   private static bool HasExactName(string parent, string name)
   {
      try
      {
         var comparisonName = OperatingSystem.IsMacOS() ? name.Normalize() : name;
         return Directory.EnumerateFileSystemEntries(parent).Select(Path.GetFileName).Count(entry =>
            (OperatingSystem.IsMacOS() ? entry?.Normalize() : entry) == comparisonName) == 1;
      }
      catch (UnauthorizedAccessException)
      {
         return false;
      }
   }

   private static byte[] HashFile(string path)
   {
      using var stream = File.OpenRead(path);
      return SHA256.HashData(stream);
   }

   private Command GitCommand(string root, string[] arguments, string? index = null)
   {
      var command = cli.Wrap("git").WithArguments(["-C", root, ..arguments]);
      return index is null ? command : command.WithEnvironmentVariables(env => env.Set("GIT_INDEX_FILE", index));
   }

   private async Task<string> GitOutput(string root, string[] arguments, string? index = null)
      => (await GitCommand(root, arguments, index).ExecuteBufferedAsync()).StandardOutput;
}
