using System.Globalization;
using System.Runtime.Versioning;
using PhoneRemote.Media;

namespace PhoneRemote.Input;

/// <summary>
/// Parses and executes one wire frame.
///
/// The wire format is deliberately terse pipe-delimited text rather than JSON:
/// a finger dragging across the pad produces a frame per animation tick, and
/// trimming per-frame parsing keeps the cursor feeling attached to the finger.
///
///   m|dx|dy    move cursor by delta
///   c|L|R|M    click button
///   d|L        button down   (press-and-hold, for dragging)
///   u|L        button up
///   s|notches  scroll vertically   (float, positive = up)
///   h|notches  scroll horizontally
///   t|text     type literal text
///   k|vk       tap a virtual-key code
///   x|action   power action: sleep, lock, shutdown, restart
///   p|seconds  seek the active media session
/// </summary>
[SupportedOSPlatform("windows10.0.17763.0")]
internal static class CommandDispatcher
{
    public static void Execute(ReadOnlySpan<char> frame, MediaMonitor? media = null)
    {
        if (frame.IsEmpty) return;

        var verb = frame[0];
        // Everything after the leading "x|" is the payload.
        var payload = frame.Length > 2 ? frame[2..] : default;

        switch (verb)
        {
            case 'm':
            {
                var split = payload.IndexOf('|');
                if (split <= 0) return;
                if (int.TryParse(payload[..split], out var dx) &&
                    int.TryParse(payload[(split + 1)..], out var dy))
                {
                    Win32Input.MoveBy(dx, dy);
                }
                break;
            }

            case 'c':
                Win32Input.Click(ParseButton(payload));
                break;

            case 'd':
                Win32Input.ButtonDown(ParseButton(payload));
                break;

            case 'u':
                Win32Input.ButtonUp(ParseButton(payload));
                break;

            case 's':
                if (TryParseNotches(payload, out var vertical))
                    Win32Input.ScrollVertical(vertical);
                break;

            case 'h':
                if (TryParseNotches(payload, out var horizontal))
                    Win32Input.ScrollHorizontal(horizontal);
                break;

            case 't':
                Win32Input.TypeText(payload.ToString());
                break;

            case 'k':
                if (ushort.TryParse(payload, out var virtualKey))
                    Win32Input.TapKey(virtualKey);
                break;

            case 'x':
                PowerActions.TryExecute(payload);
                break;

            case 'p':
                // Seeking is the one media control a synthetic keystroke cannot
                // express -- there is no virtual key for "jump to 1:23".
                if (media is not null && TryParseNotches(payload, out var seconds))
                    _ = media.SeekAsync(seconds);
                break;
        }
    }

    private static MouseButton ParseButton(ReadOnlySpan<char> payload) => payload switch
    {
        "R" => MouseButton.Right,
        "M" => MouseButton.Middle,
        _ => MouseButton.Left
    };

    private static bool TryParseNotches(ReadOnlySpan<char> payload, out double notches) =>
        double.TryParse(payload, NumberStyles.Float, CultureInfo.InvariantCulture, out notches);
}
