using CliFx.Exceptions;

namespace Husky.TaskRunner;

internal sealed class JoinedStagedArgumentInfo(
   string template,
   string placeholder,
   string separator,
   FileArgumentInfo[] files)
   : ArgumentInfo(ArgumentTypes.StagedFile, BuildArgument(template, placeholder, separator, files, file => file.GetPath()))
{
   public IReadOnlyList<FileArgumentInfo> Files => files;

   public string WithPaths(Func<FileArgumentInfo, string> getPath)
   {
      return BuildArgument(template, placeholder, separator, files, getPath);
   }

   private static string BuildArgument(string template, string placeholder, string separator,
      FileArgumentInfo[] files, Func<FileArgumentInfo, string> getPath)
   {
      var paths = files.Select(getPath).ToArray();
      var first = paths.FirstOrDefault();
      if (first is not null && template.StartsWith(placeholder, StringComparison.Ordinal))
         paths[0] = FileArgumentInfo.AsFileOperand(first);

      var joined = string.Join(separator, paths);
      // One filename needs no separator. For a list, every occurrence must be an intended boundary.
      if (paths.Length > 1 && !HasOnlyFileBoundaries(joined, separator, paths))
      {
         // Keep formerly unquoted operands compatible when the protective prefix itself introduces a delimiter.
         if (first is not null && first != paths[0] && first.All(c => c is >= ' ' and <= '~' and not ('\\' or '"')))
         {
            paths[0] = first;
            joined = string.Join(separator, paths);
            if (HasOnlyFileBoundaries(joined, separator, paths))
               return template.Replace(placeholder, joined);
         }
         throw new CommandException("A staged list contains the configured separator outside a file boundary. Use a different separator or separate file arguments.");
      }
      return template.Replace(placeholder, joined);
   }

   private static bool HasOnlyFileBoundaries(string joined, string separator, string[] paths)
   {
      var previousBoundary = -1;
      var expectedBoundary = 0;
      for (var index = 0; index < paths.Length - 1; index++)
      {
         expectedBoundary += paths[index].Length;
         if (joined.IndexOf(separator, previousBoundary + 1, StringComparison.Ordinal) != expectedBoundary)
            return false;
         previousBoundary = expectedBoundary;
         expectedBoundary += separator.Length;
      }
      return joined.IndexOf(separator, previousBoundary + 1, StringComparison.Ordinal) < 0;
   }
}
