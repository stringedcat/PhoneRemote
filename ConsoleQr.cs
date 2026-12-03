using QRCoder;

namespace PhoneRemote;

/// <summary>
/// Renders a URL as a QR code in the terminal.
///
/// Typing http://192.168.1.4:5005 on a phone keyboard is the most annoying
/// step in getting started, and it requires the user to find their own LAN
/// address first. Pointing a camera at the terminal removes both.
/// </summary>
internal static class ConsoleQr
{
    // Upper half block. Painting the foreground as the upper module and the
    // background as the lower one fits two module rows per text row, so the
    // code stays square rather than twice as tall as it is wide.
    private const string HalfBlock = "▀▀";

    public static void Write(string url, TextWriter output)
    {
        var matrix = Encode(url);
        if (matrix is null) return;

        // Explicit colours rather than relying on the terminal palette. A dark
        // themed terminal would otherwise render dark modules as light ones,
        // producing an inverted code that many scanners refuse to read.
        var colourable = !Console.IsOutputRedirected;

        for (var y = 0; y < matrix.Count; y += 2)
        {
            output.Write("  ");

            for (var x = 0; x < matrix.Count; x++)
            {
                var upper = matrix[y][x];
                var lower = y + 1 < matrix.Count && matrix[y + 1][x];

                if (colourable)
                {
                    Console.ForegroundColor = upper ? ConsoleColor.Black : ConsoleColor.White;
                    Console.BackgroundColor = lower ? ConsoleColor.Black : ConsoleColor.White;
                }

                output.Write(HalfBlock);
            }

            if (colourable) Console.ResetColor();
            output.WriteLine();
        }
    }

    /// <summary>
    /// Prints the raw module grid as ones and zeros. Diagnostic only: it makes
    /// the encoding verifiable without having to scan a screenshot.
    /// </summary>
    public static void WriteMatrix(string url, TextWriter output)
    {
        var matrix = Encode(url);
        if (matrix is null)
        {
            output.WriteLine("(encoding failed)");
            return;
        }

        foreach (var row in matrix)
            output.WriteLine(string.Concat(row.Select(dark => dark ? "1" : "0")));
    }

    /// <summary>
    /// Returns the module grid as rows of booleans, true meaning a dark module,
    /// or null if the URL cannot be encoded.
    /// </summary>
    private static List<bool[]>? Encode(string url)
    {
        try
        {
            using var generator = new QRCodeGenerator();

            // Low correction keeps the grid small, which matters when it has to
            // fit in a terminal. A screen is a clean scanning surface, so the
            // redundancy of a higher level buys nothing here.
            using var data = generator.CreateQrCode(url, QRCodeGenerator.ECCLevel.L);

            return data.ModuleMatrix
                .Select(row =>
                {
                    var cells = new bool[data.ModuleMatrix.Count];
                    for (var i = 0; i < cells.Length; i++) cells[i] = row[i];
                    return cells;
                })
                .ToList();
        }
        catch
        {
            // A QR code is a convenience. Never let it stop the server starting.
            return null;
        }
    }
}
