using System.Text;

namespace Husky.TaskRunner;

internal sealed class JoinedStagedArgumentInfo(string argument, string[] paths) : ArgumentInfo(ArgumentTypes.Static, argument)
{
   // Keep the legacy rendered argv intact; only the index lookup needs the raw Git path identities.
   public IReadOnlyList<string> Paths { get; } = paths.Select(DecodeGitPath).OfType<string>().ToArray();

   private static string? DecodeGitPath(string path)
   {
      if (!path.StartsWith('"') || !path.EndsWith('"'))
         return path;

      var escaped = path[1..^1];
      var bytes = new List<byte>(escaped.Length);
      var utf8 = new UTF8Encoding(false, true);
      try
      {
         for (var start = 0; start < escaped.Length;)
         {
            var slash = escaped.IndexOf('\\', start);
            if (slash < 0)
            {
               bytes.AddRange(utf8.GetBytes(escaped[start..]));
               break;
            }
            bytes.AddRange(utf8.GetBytes(escaped[start..slash]));
            start = slash + 1;
            if (start >= escaped.Length)
               return null;
            var marker = escaped[start++];
            if (marker is >= '0' and <= '3' && start + 1 < escaped.Length
                && escaped[start] is >= '0' and <= '7' && escaped[start + 1] is >= '0' and <= '7')
            {
               bytes.Add((byte)(((marker - '0') << 6) | ((escaped[start] - '0') << 3) | (escaped[start + 1] - '0')));
               start += 2;
               continue;
            }
            var value = marker switch
            {
               'a' => '\a', 'b' => '\b', 't' => '\t', 'n' => '\n', 'v' => '\v', 'f' => '\f', 'r' => '\r',
               '\\' or '"' => marker,
               _ => '\0'
            };
            if (value == '\0')
               return null;
            bytes.Add((byte)value);
         }
         return bytes.Contains(0) ? null : utf8.GetString(bytes.ToArray());
      }
      catch (DecoderFallbackException) { return null; }
      catch (EncoderFallbackException) { return null; }
   }
}
