namespace Husky.TaskRunner;

internal sealed class JoinedStagedArgumentInfo(string argument, PathModes pathMode, string[] paths) : ArgumentInfo(ArgumentTypes.Static, argument)
{
   public PathModes PathMode => pathMode;
   public IReadOnlyList<string> Paths => paths;
}
