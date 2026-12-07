namespace Songify.App;

/// <summary>
/// A question for the user (<see cref="MessageWindow.Ask"/>): the question itself, shown as the heading ("Remove 2 songs
/// from the list?"), what going ahead means, and the button that goes ahead ("Remove"). <paramref name="Destructive"/>:
/// it can't be undone, so the button shows it and Cancel is the default.
/// </summary>
public sealed record Question(string Title, string Text, string Action, bool Destructive = false);
