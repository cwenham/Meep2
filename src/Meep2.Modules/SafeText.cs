using System.Net.Http;
using System.Net.Sockets;
using Meep2.Shared;
using Microsoft.Data.Sqlite;

namespace Meep2.Modules;

/// <summary>
/// What an error can say wherever it's shown, however sensitive the message it's about is
/// (<see cref="SDK.Messages.ErrorMessage.SafeText"/>, sensitivity.md, Q950): why reading, writing or sending failed, in
/// words of Meep's own, without the path, the address or anything else a message may have chosen.
/// </summary>
internal static class SafeText
{
    // What .NET gives an IOException for a full disk: Unix's own numbers (ENOSPC, EDQUOT on Linux and macOS), and Windows' two.
    // Likewise 17 and 20 below are EEXIST and ENOTDIR, which making a folder gives when a file is in the way.
    private static readonly int[] s_full = [28, 122, 69, unchecked((int)0x80070070), unchecked((int)0x80070027)];

    /// <summary>Why something failed, or empty if nothing more can be said than the kind of exception, as is said anyway.</summary>
    public static string Of(Exception exception) => exception switch
    {
        UnauthorizedAccessException => "Meep isn't allowed to use that file.",
        DirectoryNotFoundException => "The folder isn't there.",
        FileNotFoundException => "The file isn't there.",
        PathTooLongException => "The path is too long.",
        HttpRequestException http => Of(http),
        SocketException socket => Of(socket),
        SqliteException sqlite => Of(sqlite),
        IOException { InnerException: SocketException socket } => Of(socket),
        RedirectedException or IOException { InnerException: RedirectedException } => RedirectedException.SafeReason,
        IOException io when Array.IndexOf(s_full, io.HResult) >= 0 => "The disk is full.",
        IOException { HResult: 17 or 20 } when !OperatingSystem.IsWindows() => "There's a file where the folder should be.",
        _ => "",
    };

    /// <summary>That a server didn't answer within a time the pipeline set.</summary>
    public static string TimedOut(TimeSpan after) => $"It timed out after {HttpFetch.Describe(after)}.";

    /// <summary>The status a server answered with.</summary>
    public static string Answered(int status) => $"The server answered {status}.";

    private static string Of(HttpRequestException exception) => exception.HttpRequestError switch
    {
        HttpRequestError.NameResolutionError => "The server's name couldn't be found.",
        HttpRequestError.SecureConnectionError => "A secure connection couldn't be made.",
        HttpRequestError.ConnectionError when exception.InnerException is SocketException socket && Of(socket) is { Length: > 0 } why => why,
        HttpRequestError.ConnectionError => "The server couldn't be reached.",
        HttpRequestError.ResponseEnded => "The server closed the connection before it had answered.",
        _ => exception.InnerException is SocketException inner ? Of(inner) : "",
    };

    private static string Of(SocketException exception) => exception.SocketErrorCode switch
    {
        SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData => "The server's name couldn't be found.",
        SocketError.ConnectionRefused => "The server refused the connection.",
        SocketError.TimedOut => "The connection timed out.",
        SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.NetworkDown or SocketError.HostDown => "The server couldn't be reached.",
        SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.Shutdown => "The connection was closed.",
        _ => "",
    };

    // SQLite's own codes: https://www.sqlite.org/rescode.html
    private static string Of(SqliteException exception) => exception.SqliteErrorCode switch
    {
        5 or 6 => "The database is in use by something else.",
        8 => "The database can't be written to.",
        13 => "The disk is full.",
        14 => "The database couldn't be opened.",
        19 => "The table has a rule that this row breaks.",
        _ => "",
    };
}
