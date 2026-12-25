using CliWrap;
using CliWrap.Buffered;
using Husky.TaskRunner;

namespace Husky.Services.Contracts;

public interface ICliWrap
{
   Task<BufferedCommandResult> ExecBufferedAsync(string fileName, string args);
   Task<BufferedCommandResult> ExecBufferedAsync(string fileName, IEnumerable<string> args);
   Task<string> ExecUtf8Async(string fileName, string args, bool skipInvalidRecords = false) =>
      HuskyCliWrap.ReadUtf8RecordsAsync(Wrap(fileName).WithArguments(args), skipInvalidRecords);
   ValueTask SetExecutablePermission(params string[] files);
   Task<CommandResult> ExecDirectAsync(string fileName, string args);
   Task<CommandResult> ExecDirectAsync(string fileName, IEnumerable<string> args);

   Task<CommandResult> RunCommandAsync(string fileName, IEnumerable<string> args, string cwd,
      OutputTypes output = OutputTypes.Verbose);
   Command Wrap(string fileName);
}
