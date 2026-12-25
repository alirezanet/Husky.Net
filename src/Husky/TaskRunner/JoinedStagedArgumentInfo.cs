namespace Husky.TaskRunner;

internal sealed class JoinedStagedArgumentInfo(string argument, string[] paths) : ArgumentInfo(ArgumentTypes.Static, argument)
{
   public IReadOnlyList<string> Paths => paths;
}
