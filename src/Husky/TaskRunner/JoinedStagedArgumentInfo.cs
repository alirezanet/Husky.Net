namespace Husky.TaskRunner;

internal sealed class JoinedStagedArgumentInfo(
   string template,
   string placeholder,
   string separator,
   FileArgumentInfo[] files)
   : ArgumentInfo(ArgumentTypes.StagedFile, template.Replace(placeholder, string.Join(separator, files.Select(file => file.Argument))))
{
   public IReadOnlyList<FileArgumentInfo> Files => files;

   public string WithPaths(Func<FileArgumentInfo, string> getPath)
   {
      return template.Replace(placeholder, string.Join(separator, files.Select(getPath)));
   }
}
