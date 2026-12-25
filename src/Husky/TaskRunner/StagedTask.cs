using System.IO.Abstractions;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using CliFx.Exceptions;
using CliWrap;
using CliWrap.Buffered;
using Husky.Services;
using Husky.Services.Contracts;
using Husky.Stdout;
using Husky.Utils;

// Needed for .Net5
// ReSharper disable once RedundantUsingDirective
using Husky.Utils.Dotnet;


namespace Husky.TaskRunner;

public class StagedTask : ExecutableTask
{
   private readonly IGit _git;
   private readonly IFileSystem _fileSystem;

   public StagedTask(ICliWrap cliWrap, IGit git, IFileSystem fileSystem, TaskInfo taskInfo) : base(cliWrap, taskInfo)
   {
      TaskType = ExecutableTaskTypes.Staged;
      _git = git;
      _fileSystem = fileSystem;
   }

   public override async Task<double> Execute()
   {
      var ordinaryPaths = TaskInfo.ArgumentInfo.OfType<FileArgumentInfo>()
         .Where(file => file.ArgumentTypes == ArgumentTypes.StagedFile)
         .Select(file => file.RelativePath).ToHashSet(StringComparer.Ordinal);
      var taskOrdinaryPaths = TaskInfo.OrdinaryStagedPaths ?? ordinaryPaths;
      var joinedOnlyPaths = TaskInfo.ArgumentInfo.OfType<JoinedStagedArgumentInfo>()
         .SelectMany(joined => joined.Files.Select(file => file.RelativePath)).Except(taskOrdinaryPaths);
      var stagedPaths = ordinaryPaths.Union(joinedOnlyPaths).ToArray();
      if (TaskInfo.NoPartial) return await NormalExecution(stagedPaths);

      var diffNames = await _git.GetDiffNameOnlyAsync();
      var partialPaths = stagedPaths.Intersect(diffNames).ToArray();
      var rootPath = await _git.GetGitPathAsync();

      var executionTime = partialPaths.Length == 0
         ? await ExecuteStagedCommand()
         : await PartialExecution(rootPath, partialPaths);
      await ReStageFiles(rootPath, stagedPaths.Except(partialPaths).ToArray());
      return executionTime;
   }

   private async Task<double> NormalExecution(string[] stagedPaths)
   {
      var executionTime = await ExecuteStagedCommand();
      if (TaskInfo.ArgumentInfo.Any(argument => argument is JoinedStagedArgumentInfo)
          && !TaskInfo.ArgumentInfo.OfType<FileArgumentInfo>().Any(file => file.ArgumentTypes == ArgumentTypes.StagedFile))
      {
         var rootPath = await _git.GetGitPathAsync();
         var paths = stagedPaths.Intersect(await _git.GetStagedFilesAsync()).ToArray();
         await StageTrackedPaths(rootPath, paths);
         return executionTime;
      }

      try
      {
         await _git.ExecAsync("update-index -g");
      }
      catch (Exception)
      {
         // Silently ignore the error if happens, we don't want to break the execution
         "⚠️ Can not update git index".Husky(ConsoleColor.Yellow);
      }

      return executionTime;
   }

   private async Task<double> PartialExecution(string rootPath, string[] partialPaths)
   {
      var stagedRecords = (await _git.GetDiffStagedRecord()).Select(ParseDiff)
         .ToDictionary(record => record.Path);
      var unjoinedPaths = TaskInfo.ArgumentInfo.OfType<FileArgumentInfo>()
         .Where(file => file.ArgumentTypes == ArgumentTypes.StagedFile)
         .Select(file => file.RelativePath).ToHashSet();
      var tempFiles = new Dictionary<string, (TemporaryFile File, byte[]? OriginalBytesHash)>();
      using var scope = new DisposableScope(() => "Cleaning up ...".LogVerbose());

      foreach (var path in partialPaths)
      {
         if (!stagedRecords.TryGetValue(path, out var record))
            throw new CommandException($"Could not find a staged entry for '{path}'.");
         if (record.Mode is not ("100644" or "100755"))
         {
            // Unjoined tasks historically stopped rather than handing a live symlink to a formatter.
            if (unjoinedPaths.Contains(path))
               throw new CommandException("Partial staging requires a regular file for unjoined staged arguments.");
            // Joined lists historically contained the worktree path; do not re-stage that entry.
            continue;
         }
         var file = new FileArgumentInfo(ArgumentTypes.StagedFile, PathModes.Absolute, path, Path.GetFullPath(path, rootPath));
         var tempFile = scope.Using(new TemporaryFile(_fileSystem, file));
         var useGitFilters = !unjoinedPaths.Contains(path);
         await using (var output = _fileSystem.File.Create(tempFile))
         {
            // Unjoined arguments retain the legacy raw-blob behavior.
            var read = _cliWrap.Wrap("git").WithArguments(useGitFilters
               ? ["-C", rootPath, "cat-file", "--filters", $"--path={path}", record.Hash]
               : ["-C", rootPath, "cat-file", "blob", record.Hash]);
            await (read | output).ExecuteAsync();
         }
         tempFiles.Add(path, (tempFile, useGitFilters ? HashFile(tempFile) : null));
      }

      string TempPathFor(FileArgumentInfo file, TemporaryFile tempFile) => file.PathMode == PathModes.Relative
         ? Path.GetRelativePath(TaskInfo.WorkingDirectory, tempFile)
         : tempFile;

      var originalArguments = TaskInfo.Arguments;
      var arguments = new List<string>();
      var insertedUnjoinedTemps = new HashSet<string>(StringComparer.Ordinal);
      for (var index = 0; index < originalArguments.Length; index++)
      {
         switch (TaskInfo.ArgumentInfo[index])
         {
            case JoinedStagedArgumentInfo joined:
               arguments.Add(joined.WithPaths(file => !unjoinedPaths.Contains(file.RelativePath)
                  && tempFiles.TryGetValue(file.RelativePath, out var tempFile)
                  ? TempPathFor(file, tempFile.File)
                  : file.GetPath()));
               break;
            case FileArgumentInfo { ArgumentTypes: ArgumentTypes.StagedFile } file
               when tempFiles.TryGetValue(file.RelativePath, out var tempFile):
               // Keep the existing behavior for unjoined arguments: format both copies.
               if (insertedUnjoinedTemps.Add(file.RelativePath))
                  arguments.Add(FileArgumentInfo.AsFileOperand(TempPathFor(file, tempFile.File)));
               arguments.Add(originalArguments[index]);
               break;
            default:
               arguments.Add(originalArguments[index]);
               break;
         }
      }

      double executionTime;
      TaskInfo.Arguments = arguments.ToArray();
      try
      {
         executionTime = await ExecuteStagedCommand();
      }
      finally
      {
         TaskInfo.Arguments = originalArguments;
      }

      foreach (var (path, (file, originalBytesHash)) in tempFiles)
      {
         if (originalBytesHash is not null)
         {
            if (!_fileSystem.File.Exists(file))
               continue; // Preserve the staged entry if the formatter removed the temporary file.
            if ((_fileSystem.File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
               throw new CommandException("A formatter replaced a temporary staged file with a link. That path was not re-staged.");
            if (HashFile(file).AsSpan().SequenceEqual(originalBytesHash))
               continue; // Do not re-clean an unchanged file if its Git filters do not round-trip.
         }
         var record = stagedRecords[path];
         var result = await _git.ExecBufferedAsync(originalBytesHash is not null
            ? ["-C", rootPath, "hash-object", "-w", $"--path={path}", "--", file]
            : ["-C", rootPath, "hash-object", "-w", "--", file]);
         var newHash = result.StandardOutput.Trim();
         if (string.IsNullOrEmpty(newHash))
            throw new CommandException($"Failed to hash the temporary file for '{path}'.");
         if (newHash == record.Hash)
            continue;

         if (originalBytesHash is not null)
         {
            var current = await _git.ExecBufferedAsync(["-C", rootPath, "--literal-pathspecs", "ls-files", "--stage", "-z", "--", path]);
            if (current.StandardOutput != $"{record.Mode} {record.Hash} 0\t{path}\0")
               throw new CommandException("The Git index changed while the formatter was running. That path was not re-staged; retry the task.");
         }
         await _git.ExecBufferedAsync(["-C", rootPath, "update-index", "--cacheinfo", $"{record.Mode},{newHash},{path}"]);
      }

      return executionTime;
   }

   private Task<double> ExecuteStagedCommand()
   {
      if (OperatingSystem.IsWindows() && TaskInfo.ArgumentInfo.Any(argument => argument is JoinedStagedArgumentInfo))
      {
         // Count the escaped argv actually sent to the process, after substituting temporary paths.
         const int maxWindowsCommandLine = 32767;
         const int quotesSpaceAndTerminator = 4;
         var command = _cliWrap.Wrap(TaskInfo.Command).WithArguments(TaskInfo.Arguments);
         if ((long)command.TargetFilePath.Length + command.Arguments.Length + quotesSpaceAndTerminator > maxWindowsCommandLine)
            throw new CommandException("A joined staged argument exceeds the Windows command-line limit. Use separate file arguments or stage fewer files.");
      }
      return base.Execute();
   }

   private byte[] HashFile(TemporaryFile file)
   {
      using var stream = _fileSystem.File.OpenRead(file);
      return SHA256.HashData(stream);
   }

   private async Task ReStageFiles(string rootPath, string[] paths)
   {
      if (paths.Length == 0)
         return;
      "Re-staging staged files...".LogVerbose();
      var ordinaryPaths = paths.Intersect(TaskInfo.ArgumentInfo.OfType<FileArgumentInfo>()
         .Where(file => file.ArgumentTypes == ArgumentTypes.StagedFile).Select(file => file.RelativePath)).ToArray();
      await StageTrackedPaths(rootPath, paths.Except(ordinaryPaths).ToArray());
      if (ordinaryPaths.Length > 0)
         await _git.ExecBufferedAsync(["-C", rootPath, "--literal-pathspecs", "add", "--", ..ordinaryPaths]);
   }

   private async Task StageTrackedPaths(string rootPath, string[] paths)
   {
      // A joined task did not previously change the index if a file vanished or became a directory.
      // Preserve that entry rather than turning a successful task into a deletion or a recursive add.
      var remainingFiles = paths.Where(path => _fileSystem.File.Exists(Path.GetFullPath(path, rootPath))).ToArray();
      if (remainingFiles.Length == 0)
         return;
      var verified = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
      if (remainingFiles.Any(path => !Git.HasExactWorktreeSpelling(rootPath, path, verified)))
      {
         throw new CommandException("A joined Git path now resolves to a different working-tree filename. That path was not re-staged.");
      }
      // Passing paths over stdin keeps Git's command line bounded on Windows, even for long joined lists.
      // Without --add or --remove Git also refuses additions and deletions if a path changes after the check above.
      await _cliWrap.Wrap("git")
         .WithArguments(["-C", rootPath, "update-index", "-z", "--stdin"])
         .WithStandardInputPipe(PipeSource.FromString(string.Join('\0', remainingFiles) + '\0'))
         .ExecuteBufferedAsync();
   }

   private static StagedRecord ParseDiff(string diff)
   {
      // Format: old-mode new-mode old-hash new-hash status, then a tab and the literal path.
      var match = Regex.Match(diff, @"^:\d+ (\d+) [a-f0-9]+ ([a-f0-9]+) [AM]\t(.+)$", RegexOptions.Singleline);
      if (!match.Success)
         throw new CommandException($"Failed to parse staged diff: {diff}");
      return new StagedRecord(match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Value);
   }

   private record StagedRecord(string Mode, string Hash, string Path);
}
