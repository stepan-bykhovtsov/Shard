using System.Text;
using Shard.Cli;

TryConfigureUtf8Console();
return ShardCliRunner.Run(args, Console.In, Console.Out, Console.Error);

static void TryConfigureUtf8Console()
{
    try
    {
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        Console.OutputEncoding = utf8NoBom;
        Console.InputEncoding = utf8NoBom;
    }
    catch
    {
        // Ignore when the host environment disallows changing console encoding.
    }
}
