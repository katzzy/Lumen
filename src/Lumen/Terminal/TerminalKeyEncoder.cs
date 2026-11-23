using System.Text;
using System.Windows.Input;

namespace Lumen.Terminal;

public static class TerminalKeyEncoder
{
    public static byte[]? Encode(Key key, ModifierKeys modifiers, ScreenBuffer buffer)
    {
        bool ctrl = (modifiers & ModifierKeys.Control) != 0;
        bool alt = (modifiers & ModifierKeys.Alt) != 0;
        bool shift = (modifiers & ModifierKeys.Shift) != 0;

        // xterm modifier parameter: 1 + shift + 2*alt + 4*ctrl.
        int mod = 1 + (shift ? 1 : 0) + (alt ? 2 : 0) + (ctrl ? 4 : 0);

        if (ctrl && key == Key.Space) return new byte[] { 0x00 };

        // Cursor keys honour both the application-cursor-keys mode and modifiers
        // (Ctrl+Left for "previous word" must send ESC[1;5D, not ESC[D).
        if (key is Key.Up or Key.Down or Key.Right or Key.Left)
        {
            char final = key switch
            {
                Key.Up => 'A',
                Key.Down => 'B',
                Key.Right => 'C',
                _ => 'D'
            };
            return Utf8(mod > 1
                ? $"\x1b[1;{mod}{final}"
                : buffer.AppCursorKeys ? $"\x1bO{final}" : $"\x1b[{final}");
        }

        if (key is Key.Home or Key.End)
        {
            char final = key == Key.Home ? 'H' : 'F';
            if (mod > 1) return Utf8($"\x1b[1;{mod}{final}");
            return Utf8(buffer.AppCursorKeys ? $"\x1bO{final}" : $"\x1b[{final}");
        }

        int? tilde = key switch
        {
            Key.Insert => 2,
            Key.Delete => 3,
            Key.PageUp => 5,
            Key.PageDown => 6,
            Key.F5 => 15,
            Key.F6 => 17,
            Key.F7 => 18,
            Key.F8 => 19,
            Key.F9 => 20,
            Key.F10 => 21,
            Key.F11 => 23,
            Key.F12 => 24,
            _ => null
        };
        if (tilde is int code)
        {
            return Utf8(mod > 1 ? $"\x1b[{code};{mod}~" : $"\x1b[{code}~");
        }

        if (key is Key.F1 or Key.F2 or Key.F3 or Key.F4)
        {
            char final = key switch
            {
                Key.F1 => 'P',
                Key.F2 => 'Q',
                Key.F3 => 'R',
                _ => 'S'
            };
            return Utf8(mod > 1 ? $"\x1b[1;{mod}{final}" : $"\x1bO{final}");
        }

        switch (key)
        {
            case Key.Enter when alt:
                // Alt+Enter is ESC CR, as xterm sends it.
                return new byte[] { 0x1B, (byte)'\r' };
            case Key.Enter:
                return Utf8(buffer.NewLineMode ? "\r\n" : "\r");
            case Key.Tab:
                return Utf8(shift ? "\x1b[Z" : "\t");
            case Key.Back when alt:
                // Alt+Backspace deletes the previous word: ESC DEL.
                return new byte[] { 0x1B, 0x7F };
            case Key.Back:
                return new byte[] { 0x7F };
            case Key.Escape:
                return new byte[] { 0x1B };
        }

        if (ctrl)
        {
            // Ctrl+Alt+<letter> keeps the ESC prefix instead of losing the Alt.
            var prefix = alt ? new byte[] { 0x1B } : Array.Empty<byte>();
            if (key >= Key.A && key <= Key.Z)
            {
                return Combine(prefix, (byte)(key - Key.A + 1));
            }

            byte? control = key switch
            {
                Key.OemOpenBrackets => 0x1B,
                Key.OemPipe => 0x1C,
                Key.OemCloseBrackets => 0x1D,
                Key.D6 => 0x1E,
                Key.OemMinus => 0x1F,
                Key.OemQuestion => 0x1F, // xterm maps Ctrl+/ to 0x1F, not DEL
                _ => null
            };
            return control is byte value ? Combine(prefix, value) : null;
        }

        if (alt)
        {
            char ch = KeyToChar(key, shift);
            if (ch != '\0') return new[] { (byte)0x1B, (byte)ch };
        }

        return null;
    }

    private static byte[] Utf8(string sequence) => Encoding.UTF8.GetBytes(sequence);

    private static byte[] Combine(byte[] prefix, byte value)
    {
        if (prefix.Length == 0) return new[] { value };
        var result = new byte[prefix.Length + 1];
        prefix.CopyTo(result, 0);
        result[^1] = value;
        return result;
    }

    private static char KeyToChar(Key key, bool shift)
    {
        if (key >= Key.A && key <= Key.Z)
        {
            char c = (char)('a' + (key - Key.A));
            return shift ? char.ToUpperInvariant(c) : c;
        }
        if (key >= Key.D0 && key <= Key.D9)
        {
            return (char)('0' + (key - Key.D0));
        }
        return key switch
        {
            Key.OemMinus => '-',
            Key.OemPlus => '=',
            Key.OemOpenBrackets => '[',
            Key.OemCloseBrackets => ']',
            Key.OemPipe => '\\',
            Key.OemSemicolon => ';',
            Key.OemQuotes => '\'',
            Key.OemComma => ',',
            Key.OemPeriod => '.',
            Key.OemQuestion => '/',
            _ => '\0'
        };
    }
}
