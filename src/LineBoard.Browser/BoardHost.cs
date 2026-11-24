using System.Runtime.InteropServices.JavaScript;

namespace LineBoard.Browser;

/// <summary>
/// The two things the board needs from the page for the BOARD PIN (main.js provides them):
/// reload into the PIN screen when the session ends, and ask /board/session whether a refused
/// socket means "signed out" or just "the KDS is unreachable".
/// </summary>
internal static partial class BoardHost
{
    [JSImport("reloadPage", "main.js")]
    internal static partial void ReloadPage();

    /// <summary>1 = signed in, 0 = signed out (401), -1 = could not reach the KDS.</summary>
    [JSImport("boardSession", "main.js")]
    [return: JSMarshalAs<JSType.Promise<JSType.Number>>]
    internal static partial Task<int> BoardSession();

    internal static async Task<bool?> SessionCheck() => await BoardSession() switch
    {
        1 => true,
        0 => false,
        _ => null,
    };
}
