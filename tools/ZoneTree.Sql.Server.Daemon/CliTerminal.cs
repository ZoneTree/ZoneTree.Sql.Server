using System.Runtime.InteropServices;

namespace ZoneTree.Sql.Server.Daemon;

/// <summary>Line-oriented so the review and the result stay in scrollback, even on a narrow terminal.</summary>
sealed partial class CliTerminal(TextWriter output, TextWriter errors, Func<string> readLine, Func<string, string> readSecret,
    bool interactive, bool color)
{
  public bool Interactive => interactive;
  bool titled;

  /// <summary>Runs this executable again through sudo with the given arguments; null where that is not offered.</summary>
  public Func<string[], int> Sudo { get; set; } = Cli.CanRunWithSudo ? Cli.RunWithSudo : null;

  public static CliTerminal ConsoleTerminal(bool batch, bool noColor, Func<string, string> env) =>
      new(Console.Out, Console.Error, Console.ReadLine, Cli.Prompt, !batch && !Console.IsInputRedirected && !Console.IsOutputRedirected,
          !noColor && !Console.IsOutputRedirected && env("NO_COLOR") == null && env("TERM") != "dumb");

  string Paint(string code, string value) => color ? $"\x1b[{code}m{value}\x1b[0m" : value;
  string Accent(string value) => Paint("1;36", value);
  string Muted(string value) => Paint("90", value);
  string Bold(string value) => Paint("1", value);
  string Good(string value) => Paint("1;32", value);
  string Warning(string value) => Paint("1;33", value);

  public void Title(string subtitle = null)
  {
    if (titled)
      return;
    titled = true;
    output.WriteLine();
    output.WriteLine($"  {Accent("◆")}  {Bold("ZoneTree.Sql")} {Accent("Server")}  {Muted($"v{Cli.Version}")}");
    if (subtitle != null)
      output.WriteLine($"  {Muted("╰")}  {subtitle}");
  }

  static string ServicePlatform => OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS / launchd" : "Linux / systemd";

  public void Header(string title)
  {
    Title($"{title}  {Muted("·  " + ServicePlatform)}");
    if (interactive)
      output.WriteLine($"     {Muted("Enter accepts the default. Ctrl+C cancels before applying.")}");
  }

  public void Section(string title) => output.WriteLine($"\n  {Accent("━")}  {Bold(title)}");
  public void Row(string key, string value) => output.WriteLine($"     {Muted(key.PadRight(14))} {value}");
  public void Done(string message) => output.WriteLine($"  {Good("✓")}  {message}");
  public void Note(string message)
  {
    output.Write($"  {Warning("!")}  ");
    Text(message);
  }
  public void Finish(string message) => output.WriteLine($"\n  {Good("◆")}  {Bold(message)}\n");

  public void Command(string label, string command)
  {
    if (20 + command.Length <= Width)
      Row(label, Accent(command));
    else
    {
      output.WriteLine($"     {Muted(label)}");
      Example(command);
    }
  }
  public void Blank() => output.WriteLine();

  // Diagnostics and all their suggested commands go to stderr, even when only one stream is redirected.
  CliTerminal Diagnostics() => new(errors, errors, readLine, readSecret, false, color && !Console.IsErrorRedirected)
  {
    titled = titled
  };

  public int Failure(string command, string message, int exitCode = 1, string example = null)
  {
    var ui = Diagnostics();
    var name = command == null ? "ztsqld" : $"ztsqld {command}";
    if (!interactive || Console.IsErrorRedirected)
    {
      errors.WriteLine($"{name}: {message}");
      if (example != null)
        errors.WriteLine(example);
      return exitCode;
    }
    ui.Title(name);
    ui.Blank();
    foreach (var line in message.Split('\n'))
    {
      errors.Write($"  {ui.Paint("1;31", "✗")}  ");
      ui.Text(line);
    }
    ui.Blank();
    if (example != null)
      ui.Command("Try", example);
    ui.Command("Help", command == null ? $"{Cli.Executable} --help" : $"{Cli.Executable} {command} --help");
    ui.Blank();
    return exitCode;
  }

  public int NeedsAdministrator(string command, string[] args, bool purge)
  {
    var ui = Diagnostics();
    var action = command switch
    {
      "install" => "Installing", "uninstall" => "Removing", "upgrade" => "Upgrading",
      "start" => "Starting", "stop" => "Stopping", "logs" => "Reading logs for", "enable" => "Enabling",
      "disable" => "Disabling", "autostart" => "Changing the boot setting of", _ => "Restarting"
    };
    var arguments = $" {command}" + string.Concat(args.Select(arg => " " + Cli.Quote(arg)));
    if (interactive && !Console.IsErrorRedirected)
      ui.Title();
    ui.Blank();
    ui.Note($"{action} the service requires administrator privileges.");
    if (command == "uninstall")
    {
      if (purge)
        ui.Note("Purge will erase the data directory, including backups.");
      else
        ui.Detail("Your databases and configuration will be kept.");
    }
    // In a terminal, run the same command as root now: sudo asks for the password, and the command goes on there.
    if (interactive && Sudo != null && !OperatingSystem.IsWindows())
    {
      ui.Blank();
      if (Confirm("Run it with sudo now?"))
        return Sudo([command, .. args]);
    }
    ui.Blank();
    if (command is "install" or "uninstall" or "upgrade")
      ui.Command("Preview", $"{Cli.Executable}{arguments} --dry-run");
    if (OperatingSystem.IsWindows())
      ui.Detail("Open PowerShell as Administrator and run the command there.");
    ui.Command(command == "uninstall" ? "Remove" : "Run", $"{Cli.Elevated}{arguments}");
    ui.Blank();
    return 1;
  }

  public int NeedsNativeBuild(string command, ServiceInstance instance)
  {
    var ui = Diagnostics();
    if (interactive && !Console.IsErrorRedirected)
      ui.Title();
    var rid = (OperatingSystem.IsWindows() ? "win-" : OperatingSystem.IsMacOS() ? "osx-" : "linux-") + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
    ui.Blank();
    ui.Note("Service installation and upgrades require the native ztsqld executable.");
    ui.Detail("Run these commands from the ZoneTree.Sql.Server.Daemon project directory.");
    ui.Blank();
    ui.Command("Publish", $"dotnet publish -c Release -r {rid}");
    var exe = OperatingSystem.IsWindows() ? "ztsqld.exe" : "ztsqld";
    ui.Command("Run", $"{Cli.Elevate}./bin/Release/net11.0/{rid}/publish/{exe} {command} {instance.Argument}");
    ui.Blank();
    return 1;
  }

  public void Event(string level, string message)
  {
    var glyph = level switch
    {
      "error" => Paint("1;31", "✗"),
      "warn" => Warning("!"),
      _ => Accent("·")
    };
    output.WriteLine($"  {Muted(DateTime.Now.ToString("HH:mm:ss"))}  {glyph}  {message}");
  }

  public void Step(string pending, Action work, string completed)
  {
    if (interactive && color)
    {
      output.Write($"  {Accent("…")}  {pending}");
      output.Flush();
    }
    try
    {
      work();
    }
    finally
    {
      if (interactive && color)
        output.Write("\r\x1b[2K");
    }
    Done(completed);
  }

  public void InstanceRow(string name, string state, string startup, string pid, string version, string listen, string data) =>
      output.WriteLine($"{name,-20}  {state,-10}  {startup,-9}  {pid,7}  {version,-12}  {listen}  {data}");

  public void State(string state)
  {
    var indicator = state switch
    {
      "active" => Good("● Running"),
      "failed" => Paint("1;31", "● Failed"),
      "inactive" => Muted("○ Stopped"),
      _ => Warning("● " + state)
    };
    Row("Service", indicator);
  }

  string Prompt(string label, string hint) => $"  {Accent("›")}  {label} {hint} ";

  string Read(string label, string hint)
  {
    output.Write(Prompt(label, hint));
    output.Flush();
    return readLine()?.Trim() ?? throw new OperationCanceledException();
  }

  public T Ask<T>(string label, string fallback, Func<string, T> validate)
  {
    if (!interactive)
      return validate(fallback);
    while (true)
    {
      var value = Read(label, Accent($"[{fallback}]"));
      try
      {
        return validate(value.Length == 0 ? fallback : value);
      }
      catch (ArgumentException e)
      {
        Note(e.Message);
      }
    }
  }

  public bool Confirm(string label, bool yes = true)
  {
    if (!interactive)
      return yes;
    while (true)
    {
      switch (Read(label, Accent(yes ? "[Y/n]" : "[y/N]")).ToLowerInvariant())
      {
        case "": return yes;
        case "y" or "yes": return true;
        case "n" or "no": return false;
        default: Note("Enter y or n."); break;
      }
    }
  }

  public void ConfirmPurge(string data)
  {
    if (!interactive)
      throw new ArgumentException("--purge requires an interactive terminal to confirm the data directory.");
    if (Read("Type the directory to erase", Warning(data)) != data)
      throw new OperationCanceledException();
  }

  public string ServicePassword(string user)
  {
    if (!interactive)
      throw new ArgumentException("Supply --service-password-file or ZTSQLD_SERVICE_PASSWORD for the Windows service account.");
    return readSecret(Prompt($"Windows password for {user}", Muted("(hidden)")));
  }

  public string Password(string user)
  {
    if (!interactive)
      throw new ArgumentException("Supply --admin-password-file or ZTSQLD_ADMIN_PASSWORD for a new data directory.");
    while (true)
    {
      var password = readSecret(Prompt($"Password for {user}", Muted("(hidden)")));
      if (string.IsNullOrEmpty(password))
        Note("Choose a non-empty password.");
      else if (password != readSecret(Prompt("Confirm password", Muted("(hidden)"))))
        Note("Passwords differ. Try again.");
      else
        return password;
    }
  }
}
