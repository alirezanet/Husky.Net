using System.Text;
using CliFx.Exceptions;
using CliWrap;
using CliWrap.Buffered;
using CliWrap.Exceptions;
using Husky.Services.Contracts;
using Husky.Stdout;
using Husky.Utils;

namespace Husky.Services;

public class Git : IGit
{
   private static readonly HashSet<string> WindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
   {
      "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
      "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
      "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³"
   };

   private readonly ICliWrap _cliWrap;
   private readonly AsyncLazy<string> _currentBranch;
   private readonly AsyncLazy<string> _gitDirRelativePath;
   private readonly AsyncLazy<string[]> _GitFiles;
   private readonly AsyncLazy<string> _gitPath;
   private readonly AsyncLazy<string> _huskyPath;
   private readonly AsyncLazy<string[]> _lastCommitFiles;
   private readonly AsyncLazy<string[]> _stagedFiles;

   public Git(ICliWrap cliWrap)
   {
      _cliWrap = cliWrap;
      _gitPath = new AsyncLazy<string>(GetGitPath);
      _huskyPath = new AsyncLazy<string>(GetHuskyPath);
      _stagedFiles = new AsyncLazy<string[]>(GetStagedFiles);
      _GitFiles = new AsyncLazy<string[]>(GetGitFiles);
      _lastCommitFiles = new AsyncLazy<string[]>(GetLastCommitFiles);
      _currentBranch = new AsyncLazy<string>(GetCurrentBranch);
      _gitDirRelativePath = new AsyncLazy<string>(GetGitDirRelativePath);
   }

   public async Task<string[]> GetDiffNameOnlyAsync()
   {
      var output = await ReadGitPathOutput("diff --name-only -z --no-relative --no-ext-diff --no-renames", "git diff failed",
         skipInvalidRecords: true);
      return output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
   }

   public async Task<string[]> GetStagedFilesAsync()
   {
      return await _stagedFiles;
   }

   public async Task<string[]> GitFilesAsync()
   {
      return await _GitFiles;
   }

   public async Task<string[]> GetLastCommitFilesAsync()
   {
      return await _lastCommitFiles;
   }

   public async Task<string> GetGitPathAsync()
   {
      return await _gitPath;
   }

   public async Task<string> GetGitDirRelativePathAsync()
   {
      return await _gitDirRelativePath;
   }

   public async Task<string> GetCurrentBranchAsync()
   {
      return await _currentBranch;
   }

   public async Task<string> GetHuskyPathAsync()
   {
      return await _huskyPath;
   }

   /// <inheritdoc/>
   /// <exception cref="Exception">Command exited in non zero code</exception>
   /// <exception cref="CommandException">Exception while executing command</exception>
   public async Task<bool> IsSubmodule(string path)
   {
      try
      {
         var result = await ExecBufferedAsync($"-C \"{path}\" rev-parse --show-superproject-working-tree");
         if (result.ExitCode != 0)
            throw new Exception($"Failed to determine git configuration: {result.ExitCode}");

         return !string.IsNullOrWhiteSpace(result.StandardOutput);
      }
      catch (Exception e)
      {
         e.Message.LogVerbose(ConsoleColor.DarkRed);
         throw new CommandException("Could not determine git configuration", innerException: e);
      }
   }

   /// <inheritdoc/>
   /// <exception cref="Exception">Command exited in non zero code</exception>
   /// <exception cref="CommandException">Exception while executing command</exception>
   public async Task<string> GetGitDirectory(string path)
   {
      try
      {
         var result = await ExecBufferedAsync($"-C \"{path}\" rev-parse --git-dir");
         if (result.ExitCode != 0)
            throw new Exception($"Failed to determine .git directory path: {result.ExitCode}");

         return result.StandardOutput.Trim();
      }
      catch (Exception e)
      {
         e.Message.LogVerbose(ConsoleColor.DarkRed);
         throw new CommandException("Could not determine .git directory path", innerException: e);
      }
   }

   public async Task<string[]> GetDiffStagedRecord()
   {
      var output = await ReadGitPathOutput("diff --cached --raw --no-abbrev -z --no-relative --no-ext-diff --diff-filter=AM --no-renames --ita-invisible-in-index",
         "Could not find the staged files");
      return output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
         .Chunk(2)
         .Select(record => string.Join('\t', record))
         .ToArray();
   }

   private async Task<string> GetGitDirRelativePath()
   {
      try
      {
         var result = await ExecBufferedAsync("rev-parse --path-format=relative --git-dir");
         if (result.ExitCode != 0)
            throw new Exception($"Exit code: {result.ExitCode}"); // break execution

         return result.StandardOutput.Trim();
      }
      catch (Exception e)
      {
         e.Message.LogVerbose(ConsoleColor.DarkRed);
         throw new CommandException("Could not find git directory", innerException: e);
      }
   }

   private async Task<string> GetCurrentBranch()
   {
      try
      {
         var result = await ExecBufferedAsync("branch --show-current");
         if (result.ExitCode != 0)
            throw new Exception($"Exit code: {result.ExitCode}"); // break execution

         return result.StandardOutput.Trim();
      }
      catch (Exception e)
      {
         e.Message.LogVerbose(ConsoleColor.DarkRed);
         throw new CommandException("Could not find git path", innerException: e);
      }
   }

   public Task<CommandResult> ExecAsync(string args)
   {
      return _cliWrap.ExecDirectAsync("git", args);
   }

   public Task<CommandResult> ExecAsync(IEnumerable<string> args)
   {
      return _cliWrap.ExecDirectAsync("git", args);
   }

   public Task<BufferedCommandResult> ExecBufferedAsync(string args)
   {
      return _cliWrap.ExecBufferedAsync("git", args);
   }

   public Task<BufferedCommandResult> ExecBufferedAsync(IEnumerable<string> args)
   {
      return _cliWrap.ExecBufferedAsync("git", args);
   }

   private async Task<string> GetHuskyPath()
   {
      try
      {
         var result = await ExecBufferedAsync("config --get core.hooksPath");
         if (result.ExitCode != 0)
            throw new Exception($"Exit code: {result.ExitCode}"); // break execution

         return result.StandardOutput.Trim();
      }
      catch (Exception e)
      {
         e.Message.LogVerbose(ConsoleColor.DarkRed);
         throw new CommandException("Could not find Husky path", innerException: e);
      }
   }

   private async Task<string> GetGitPath()
   {
      try
      {
         var result = await ExecBufferedAsync("rev-parse --show-toplevel");
         if (result.ExitCode != 0)
            throw new Exception($"Exit code: {result.ExitCode}"); // break execution

         return result.StandardOutput.Trim();
      }
      catch (Exception e)
      {
         e.Message.LogVerbose(ConsoleColor.DarkRed);
         throw new CommandException("Could not find git path", innerException: e);
      }
   }

   private async Task<string[]> GetLastCommitFiles()
   {
      try
      {
         var result = await ExecBufferedAsync("diff --diff-filter=d --name-only HEAD^");
         if (result.ExitCode != 0)
            throw new Exception($"Exit code: {result.ExitCode}"); // break execution

         return result.StandardOutput
             .Trim()
             .Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries);
      }
      catch (Exception e)
      {
         e.Message.LogVerbose(ConsoleColor.DarkRed);
         throw new CommandException("Could not find the last commit files", innerException: e);
      }
   }

   private async Task<string[]> GetStagedFiles()
   {
      var output = await ReadGitPathOutput("diff --staged --name-only -z --no-relative --no-ext-diff --diff-filter=AM --ita-invisible-in-index",
         "Could not find the staged files");
      var paths = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
      if (OperatingSystem.IsWindows() && paths.Length > 0)
      {
         var invalid = Path.GetInvalidFileNameChars();
         var selected = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
         var exact = paths.ToHashSet(StringComparer.Ordinal);
         var root = await GetGitPathAsync();
         var verified = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
         foreach (var path in paths)
         {
            // Git paths use '/'. Do not let a literal Windows separator or a normalized spelling resolve to another file.
            if (path.Split('/').Any(segment => segment.IndexOfAny(invalid) >= 0
                  || segment.EndsWith('.') || segment.EndsWith(' ')
                  || WindowsDeviceNames.Contains(segment.Split('.', 2)[0].TrimEnd(' '))))
               throw new CommandException("A staged Git path cannot be represented on Windows without changing its name. Rename or unstage it.");
            if (!HasExactWorktreeSpelling(root, path, verified))
               throw new CommandException("A staged Git path resolves to a different Windows filename. Rename or unstage it.");
         }
         if (exact.Count > selected.Count && paths.GroupBy(path => path, StringComparer.OrdinalIgnoreCase)
               .Any(group => group.Count() > 1 && group.Any(path => !WorktreeEntryExists(root, path))))
            throw new CommandException("Husky cannot distinguish case-only index paths on Windows while a working-tree entry is missing.");
         // Even a path unchanged relative to HEAD can alias a staged name on a case-insensitive volume.
         var index = await ReadGitPathOutput("ls-files -z --full-name -- :/", "Could not check the Windows index paths", skipInvalidRecords: true);
         foreach (var indexPath in index.Split('\0', StringSplitOptions.RemoveEmptyEntries))
         {
            var windowsPath = string.Join('/', indexPath.Replace('\\', '/').Split('/').Select(segment => segment.TrimEnd('.', ' ')));
            if (selected.Contains(windowsPath) && !exact.Contains(indexPath)
                && (!WorktreeEntryExists(root, indexPath) || !HasExactWorktreeSpelling(root, indexPath, verified)))
               throw new CommandException("A staged Git path aliases another index entry on Windows. Rename or unstage it.");
         }
      }
      else if (paths.Length > 0)
      {
         var root = await GetGitPathAsync();
         var verified = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
         if (paths.Any(path => !HasExactWorktreeSpelling(root, path, verified)))
            throw new CommandException("A staged Git path resolves to a different working-tree filename. Rename or unstage it.");
      }
      return paths;
   }

   private static bool WorktreeEntryExists(string root, string path)
   {
      var fullPath = Path.Combine(root, path);
      return File.Exists(fullPath) || Directory.Exists(fullPath);
   }

   internal static bool HasExactWorktreeSpelling(string root, string path, Dictionary<string, HashSet<string>> verified)
   {
      var parent = root;
      foreach (var name in path.Split('/'))
      {
         var candidate = Path.Combine(parent, name);
         if (File.Exists(candidate) || Directory.Exists(candidate))
         {
            if (!verified.TryGetValue(parent, out var siblings))
            {
               siblings = Directory.EnumerateFileSystemEntries(parent).Select(entry => Path.GetFileName(entry)!)
                  .ToHashSet(StringComparer.Ordinal);
               verified.Add(parent, siblings);
            }
            if (!siblings.Contains(name))
               return false;
         }
         parent = candidate;
      }
      return true;
   }

   private async Task<string> ReadGitPathOutput(string args, string errorMessage, bool skipInvalidRecords = false)
   {
      try
      {
         return await _cliWrap.ExecUtf8Async("git", args, skipInvalidRecords);
      }
      catch (DecoderFallbackException e)
      {
         throw new CommandException("A staged Git path is not valid UTF-8. Rename the file or unstage it before running this task.", innerException: e);
      }
      catch (Exception e)
      {
         e.Message.LogVerbose(ConsoleColor.DarkRed);
         throw new CommandException(errorMessage, innerException: e);
      }
   }

   private async Task<string[]> GetGitFiles()
   {
      try
      {
         var result = await ExecBufferedAsync("ls-files");
         if (result.ExitCode != 0)
            throw new Exception($"Exit code: {result.ExitCode}"); // break execution

         return result.StandardOutput
             .Trim()
             .Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries);
      }
      catch (Exception e)
      {
         e.Message.LogVerbose(ConsoleColor.DarkRed);
         throw new CommandException("Could not find the committed files", innerException: e);
      }
   }
}
