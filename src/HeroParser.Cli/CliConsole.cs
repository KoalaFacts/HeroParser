using System;
using System.Threading;
using System.Threading.Tasks;
using HeroParser.Console;

namespace HeroParser.Cli;

/// <summary>
/// Writes command messages to the terminal, or collects them as plain text when created with a list.
/// The MCP server collects them because its standard output carries protocol messages only.
/// </summary>
internal readonly struct CliConsole(List<string>? messages)
{
    private bool Collect(string message)
    {
        if (messages is null)
            return false;
        messages.Add(message);
        return true;
    }

    public void Info(string message)
    {
        if (Collect(message))
            return;
        string escaped = Markup.Escape(message);
        AnsiConsole.MarkupLine($"[grey][[info]][/] {escaped}");
    }

    public void Success(string message)
    {
        if (Collect(message))
            return;
        string escaped = Markup.Escape(message);
        AnsiConsole.MarkupLine($"[green]✓[/] [bold green]{escaped}[/]");
    }

    public void Warning(string message)
    {
        if (Collect(message))
            return;
        string escaped = Markup.Escape(message);
        AnsiConsole.MarkupLine($"[yellow bold]⚠[/] [yellow]{escaped}[/]");
    }

    public void Error(string message)
    {
        if (Collect(message))
            return;
        string escaped = Markup.Escape(message);
        AnsiConsole.MarkupLine($"[red bold]✗ Error:[/] [red]{escaped}[/]");
    }

    public void Highlight(string title, string content)
    {
        string escTitle = Markup.Escape(title);
        string escContent = Markup.Escape(content);
        AnsiConsole.MarkupLine($"[cyan bold]{escTitle}[/]: {escContent}");
    }

    public void Header(string title)
    {
        var rule = new Rule($"[blue bold]{Markup.Escape(title)}[/]");
        rule.Centered();
        AnsiConsole.Write(rule);
    }

    public async Task<T> RunWithSpinnerAsync<T>(string message, Func<CancellationToken, Task<T>> taskFunc, CancellationToken cancellationToken = default)
    {
        return await AnsiConsole.Status()
            .Spinner(Spinner.Known.Dots)
            .StartAsync(message, async ctx =>
            {
                return await taskFunc(cancellationToken).ConfigureAwait(false);
            });
    }
}
