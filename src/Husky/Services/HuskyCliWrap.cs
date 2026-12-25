using System.Runtime.InteropServices;
using System.Text;
using CliWrap;
using CliWrap.Buffered;
using Husky.Services.Contracts;
using Husky.Stdout;
using Husky.TaskRunner;

namespace Husky.Services;

public class HuskyCliWrap : ICliWrap
{
   public async Task<BufferedCommandResult> ExecBufferedAsync(string fileName, string args)
   {
      try
      {
         var result = await CliWrap.Cli
             .Wrap(fileName)
             .WithArguments(args)
             .ExecuteBufferedAsync();
         return result;
      }
      catch (Exception)
      {
         $"failed to execute command '{fileName}'".LogErr();
         throw;
      }
   }

   public async Task<BufferedCommandResult> ExecBufferedAsync(string fileName, IEnumerable<string> args)
   {
      try
      {
         var result = await CliWrap.Cli
             .Wrap(fileName)
             .WithArguments(args)
             .ExecuteBufferedAsync();
         return result;
      }
      catch (Exception)
      {
         $"failed to execute command '{fileName}'".LogErr();
         throw;
      }
   }

   internal static async Task<string> ReadUtf8RecordsAsync(Command command, bool skipInvalidRecords)
   {
      using var output = new MemoryStream();
      await command
         .WithStandardOutputPipe(PipeTarget.ToStream(output))
         .WithStandardErrorPipe(PipeTarget.ToDelegate(line => line.LogVerbose(ConsoleColor.DarkRed)))
         .ExecuteAsync();
      // Do not strip BOM bytes or replace invalid byte sequences in Git pathnames.
      var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
      var bytes = output.GetBuffer();
      var length = checked((int)output.Length);
      try
      {
         return encoding.GetString(bytes, 0, length);
      }
      catch (DecoderFallbackException) when (skipInvalidRecords)
      {
         // These names cannot be passed losslessly to .NET filesystem APIs. Keep every other Git record intact.
         var decoded = new StringBuilder();
         var start = 0;
         for (var index = 0; index < length; index++)
         {
            if (bytes[index] != 0)
               continue;
            try
            {
               decoded.Append(encoding.GetString(bytes, start, index + 1 - start));
            }
            catch (DecoderFallbackException)
            {
               "Ignoring a Git pathname that is not valid UTF-8.".LogVerbose();
            }
            start = index + 1;
         }
         return decoded.ToString();
      }
   }

   public async ValueTask SetExecutablePermission(params string[] files)
   {
      if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
         return;
      var args = new[] { "+x" }.Concat(files);
      var ps = CliWrap.Cli
          .Wrap("chmod")
          .WithArguments(args)
          .WithStandardErrorPipe(PipeTarget.ToDelegate(q => q.LogVerbose(ConsoleColor.DarkRed)))
          .WithValidation(CommandResultValidation.None);
      var result = await ps.ExecuteAsync();
      if (result.ExitCode != 0)
         "failed to add executable permissions".Log(ConsoleColor.Yellow);
   }

   public async Task<CommandResult> ExecDirectAsync(string fileName, string args)
   {
      var result = await CliWrap.Cli
          .Wrap(fileName)
          .WithArguments(args)
          .WithValidation(CommandResultValidation.None)
          .WithStandardOutputPipe(PipeTarget.ToDelegate(q => q.Log()))
          .WithStandardErrorPipe(PipeTarget.ToDelegate(q => q.LogErr()))
          .ExecuteAsync();
      return result;
   }

   public async Task<CommandResult> ExecDirectAsync(string fileName, IEnumerable<string> args)
   {
      var result = await CliWrap.Cli
          .Wrap(fileName)
          .WithArguments(args)
          .WithValidation(CommandResultValidation.None)
          .WithStandardOutputPipe(PipeTarget.ToDelegate(q => q.Log()))
          .WithStandardErrorPipe(PipeTarget.ToDelegate(q => q.LogErr()))
          .ExecuteAsync();
      return result;
   }

   public async Task<CommandResult> RunCommandAsync(
       string fileName,
       IEnumerable<string> args,
       string cwd,
       OutputTypes output = OutputTypes.Verbose
   )
   {
      var ps = CliWrap.Cli
          .Wrap(fileName)
          .WithWorkingDirectory(cwd)
          .WithArguments(args)
          .WithValidation(CommandResultValidation.None)
          .WithStandardOutputPipe(PipeTarget.ToDelegate(q => LogStandardOutput(q, output)))
          .WithStandardErrorPipe(PipeTarget.ToDelegate(q => LogStandardError(q, output)));

      if (!string.IsNullOrEmpty(cwd))
         ps = ps.WithWorkingDirectory(cwd);

      return await ps.ExecuteAsync();
   }

   public Command Wrap(string fileName)
   {
      return CliWrap.Cli.Wrap(fileName);
   }

   private static void LogStandardOutput(string stdout, OutputTypes output)
   {
      switch (output)
      {
         case OutputTypes.Always:
            stdout.Log();
            break;
         case OutputTypes.Verbose:
            stdout.LogVerbose();
            break;
         case OutputTypes.Never:
            break;
         default:
            throw new ArgumentOutOfRangeException(
                nameof(output),
                output,
                "Supported (always, never, verbose)"
            );
      }
   }

   private static void LogStandardError(string stdout, OutputTypes output)
   {
      switch (output)
      {
         case OutputTypes.Always:
            stdout.LogErr();
            break;
         case OutputTypes.Verbose:
            stdout.LogVerbose(ConsoleColor.DarkRed);
            break;
         case OutputTypes.Never:
            break;
         default:
            throw new ArgumentOutOfRangeException(
                nameof(output),
                output,
                "Supported (always, never, verbose)"
            );
      }
   }
}
