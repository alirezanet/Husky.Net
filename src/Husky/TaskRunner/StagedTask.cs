using System.IO.Abstractions;
using System.Text.RegularExpressions;
using CliFx.Exceptions;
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
      if (TaskInfo.NoPartial) return await NormalExecution();

      var stagedPaths = TaskInfo.ArgumentInfo.SelectMany(argument => argument switch
      {
         JoinedStagedArgumentInfo joined => joined.Files.Select(file => file.RelativePath),
         FileArgumentInfo { ArgumentTypes: ArgumentTypes.StagedFile } file => [file.RelativePath],
         _ => Array.Empty<string>()
      }).Distinct().ToArray();
      var diffNames = await _git.GetDiffNameOnlyAsync();
      var partialPaths = stagedPaths.Intersect(diffNames).ToArray();
      var rootPath = await _git.GetGitPathAsync();

      var executionTime = partialPaths.Length == 0
         ? await base.Execute()
         : await PartialExecution(rootPath, partialPaths);
      await ReStageFiles(rootPath, stagedPaths.Except(partialPaths).ToArray());
      return executionTime;
   }

   private async Task<double> NormalExecution()
   {
      var executionTime = await base.Execute();
      // in staged mode, we should update the git index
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
         .Where(record => record.Mode is "100644" or "100755")
         .ToDictionary(record => record.Path);
      var tempFiles = new Dictionary<string, TemporaryFile>();
      using var scope = new DisposableScope(() => "Cleaning up ...".LogVerbose());

      foreach (var path in partialPaths)
      {
         if (!stagedRecords.TryGetValue(path, out var record))
            throw new CommandException($"Could not find a staged regular file for '{path}'.");
         var file = new FileArgumentInfo(ArgumentTypes.StagedFile, PathModes.Absolute, path, Path.GetFullPath(path, rootPath));
         var tempFile = scope.Using(new TemporaryFile(_fileSystem, file));
         await using var output = _fileSystem.File.Create(tempFile);
         await (_cliWrap.Wrap("git").WithArguments(["-C", rootPath, "cat-file", "blob", record.Hash]) | output).ExecuteAsync();
         tempFiles.Add(path, tempFile);
      }

      string TempPathFor(FileArgumentInfo file, TemporaryFile tempFile) => file.PathMode == PathModes.Relative
         ? Path.GetRelativePath(TaskInfo.WorkingDirectory, tempFile)
         : tempFile;

      var originalArguments = TaskInfo.Arguments;
      var arguments = new List<string>();
      for (var index = 0; index < originalArguments.Length; index++)
      {
         switch (TaskInfo.ArgumentInfo[index])
         {
            case JoinedStagedArgumentInfo joined:
               arguments.Add(joined.WithPaths(file => tempFiles.TryGetValue(file.RelativePath, out var tempFile)
                  ? TempPathFor(file, tempFile)
                  : file.Argument));
               break;
            case FileArgumentInfo { ArgumentTypes: ArgumentTypes.StagedFile } file
               when tempFiles.TryGetValue(file.RelativePath, out var tempFile):
               // Keep the existing behavior for unjoined arguments: format both copies.
               arguments.Add(TempPathFor(file, tempFile));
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
         executionTime = await base.Execute();
      }
      finally
      {
         TaskInfo.Arguments = originalArguments;
      }

      foreach (var (path, file) in tempFiles)
      {
         var record = stagedRecords[path];
         var result = await _git.ExecBufferedAsync(["-C", rootPath, "hash-object", "-w", file]);
         var newHash = result.StandardOutput.Trim();
         if (string.IsNullOrEmpty(newHash))
            throw new CommandException($"Failed to hash the temporary file for '{path}'.");
         if (newHash == record.Hash)
            continue;

         $"Updating index entry for {path}".LogVerbose();
         await _git.ExecBufferedAsync(["-C", rootPath, "update-index", "--cacheinfo", $"{record.Mode},{newHash},{path}"]);
      }

      return executionTime;
   }

   private async Task ReStageFiles(string rootPath, string[] paths)
   {
      if (paths.Length == 0)
         return;
      "Re-staging staged files...".LogVerbose();
      string.Join(Environment.NewLine, paths).LogVerbose();
      await _git.ExecBufferedAsync(["-C", rootPath, "--literal-pathspecs", "add", "--", ..paths]);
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
