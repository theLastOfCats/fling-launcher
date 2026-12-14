using FlingLauncher.Cli;

namespace FlingLauncher.CliApp;

internal static class Program
{
    public static int Main(string[] args)
    {
        // Accept both `fling-launcher-cli <cmd> ...` and `fling-launcher-cli --cli <cmd> ...`
        // for drop-in compatibility with the desktop binary's `--cli` flag.
        var cliArgs = args.Length > 0 && args[0] == "--cli" ? args[1..] : args;

        if (cliArgs.Length == 0 || cliArgs[0] is "-h" or "--help" or "help")
        {
            PrintUsage(Console.Out);
            return 0;
        }

        if (cliArgs[0] is "-v" or "--version")
            return CliRunner.Run(["version"]);

        return CliRunner.Run(cliArgs);
    }

    private static void PrintUsage(TextWriter writer)
    {
        writer.WriteLine($"fling-launcher-cli {CliRunner.AppVersion} — headless JSON CLI for FLiNG Launcher");
        writer.WriteLine();
        writer.WriteLine("Usage:");
        writer.WriteLine("  fling-launcher-cli [--cli] <command> [options]");
        writer.WriteLine();
        writer.WriteLine("Commands:");
        writer.WriteLine("  version                                             Print launcher version as JSON");
        writer.WriteLine("  games                                               List discovered Steam/Faugus/local games");
        writer.WriteLine("  status   --appid <id>                               Check running state, prefix, and downloaded trainers");
        writer.WriteLine("  search   --appid <id> | --query <text>              Search FLiNG catalog for matching trainers");
        writer.WriteLine("  releases --slug <slug>                              List standalone trainer releases for a FLiNG page");
        writer.WriteLine("  download --appid <id> --url <url> --page <url> [--label <name>]");
        writer.WriteLine("                                                      Download, verify, and extract a FLiNG trainer");
        writer.WriteLine("  run      --appid <id> --confirm [--dir <name>]      Launch a verified trainer alongside a running game");
        writer.WriteLine("  delete   --appid <id> --dir <name>                  Delete a downloaded trainer directory");
        writer.WriteLine();
        writer.WriteLine("All commands emit machine-readable JSON on stdout.");
    }
}
