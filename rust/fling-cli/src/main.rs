use std::io::Write;

use fling_cli::APP_VERSION;

fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();

    // Accept both `fling-cli <cmd> ...` and `fling-cli --cli <cmd> ...` for drop-in compatibility
    // with the desktop binary's `--cli` flag.
    let cli_args = if args.first().map(|arg| arg == "--cli").unwrap_or(false) {
        &args[1..]
    } else {
        &args[..]
    };

    let first = cli_args.first().map(String::as_str);
    if cli_args.is_empty() || matches!(first, Some("-h" | "--help" | "help")) {
        let stdout = std::io::stdout();
        let mut lock = stdout.lock();
        print_usage(&mut lock);
        let _ = lock.flush();
        return;
    }

    let stdout = std::io::stdout();
    let mut lock = stdout.lock();
    let code = if matches!(first, Some("-v" | "--version")) {
        fling_cli::run(&["version".to_string()], &mut lock, None)
    } else {
        fling_cli::run(cli_args, &mut lock, None)
    };
    let _ = lock.flush();
    drop(lock);
    if code != 0 {
        std::process::exit(code);
    }
}

fn print_usage(writer: &mut dyn Write) {
    let _ = writeln!(
        writer,
        "fling-cli {APP_VERSION} — headless JSON CLI for FLiNG Launcher"
    );
    let _ = writeln!(writer);
    let _ = writeln!(writer, "Usage:");
    let _ = writeln!(writer, "  fling-cli [--cli] <command> [options]");
    let _ = writeln!(writer);
    let _ = writeln!(writer, "Commands:");
    let _ = writeln!(
        writer,
        "  version                                             Print launcher version as JSON"
    );
    let _ = writeln!(
        writer,
        "  games                                               List discovered Steam/Faugus/local games"
    );
    let _ = writeln!(
        writer,
        "  status   --appid <id>                               Check running state, prefix, and downloaded trainers"
    );
    let _ = writeln!(
        writer,
        "  search   --appid <id> | --query <text>              Search FLiNG catalog for matching trainers"
    );
    let _ = writeln!(
        writer,
        "  releases --slug <slug>                              List standalone trainer releases for a FLiNG page"
    );
    let _ = writeln!(
        writer,
        "  download --appid <id> --url <url> --page <url> [--label <name>]"
    );
    let _ = writeln!(
        writer,
        "                                                      Download, verify, and extract a FLiNG trainer"
    );
    let _ = writeln!(
        writer,
        "  run      --appid <id> --confirm [--dir <name>]      Launch a verified trainer alongside a running game"
    );
    let _ = writeln!(
        writer,
        "  delete   --appid <id> --dir <name>                  Delete a downloaded trainer directory"
    );
    let _ = writeln!(writer);
    let _ = writeln!(writer, "All commands emit machine-readable JSON on stdout.");
}
