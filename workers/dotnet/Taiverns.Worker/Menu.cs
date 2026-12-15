namespace Taiverns.Worker;

/// <summary>An answer offered at the terminal.</summary>
public sealed record MenuOption(string Text);

/// <summary>Asks a question at the terminal, and gives the index of the option picked (<see cref="Terminal.ChooseAsync"/>).</summary>
public delegate Task<int> Choose(string question, IReadOnlyList<MenuOption> options, CancellationToken cancellation);
