using CliFx.Exceptions;

namespace Husky.TaskRunner;

internal sealed class JoinedStagedArgumentInfo(
   string template,
   string placeholder,
   string separator,
   FileArgumentInfo[] files)
   : ArgumentInfo(ArgumentTypes.Static, template.Replace(placeholder, string.Join(separator, files.Select(file => file.Argument))))
{
   public IReadOnlyList<FileArgumentInfo> Files => files;

   public string WithPaths(Func<FileArgumentInfo, string> getPath)
   {
      var paths = files.Select(getPath).ToArray();
      if (paths.SequenceEqual(files.Select(file => file.Argument)))
         return Argument;

      var list = string.Join(separator, paths);
      var ambiguous = paths.Length == 1
         ? !files[0].Argument.Contains(separator, StringComparison.Ordinal) && paths[0].Contains(separator, StringComparison.Ordinal)
         : !list.Split(separator, StringSplitOptions.None).SequenceEqual(paths);
      if (ambiguous)
         throw new CommandException("Temporary staged paths cannot be joined using this separator. Use a different separator or separate arguments.");
      return template.Replace(placeholder, list);
   }
}
