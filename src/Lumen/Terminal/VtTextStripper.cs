namespace Lumen.Terminal;

/// <summary>
/// Removes VT escape sequences from a stream of decoded text.
///
/// Expect rules used to be matched against text that still contained colour and
/// cursor codes, so a prompt split by an escape sequence ("logi" ESC "[32m" "n:")
/// never matched. The state machine survives chunk boundaries.
/// </summary>
public sealed class VtTextStripper
{
    private enum State
    {
        Text,
        Escape,
        Csi,
        Osc,
        OscEscape,
        Dcs,
        DcsEscape
    }

    private State _state = State.Text;

    public void Reset() => _state = State.Text;

    public string Strip(string text)
    {
        if (text.Length == 0) return text;

        // Fast path: no escape byte and no string in progress.
        if (_state == State.Text && text.IndexOf('\x1b') < 0) return text;

        var result = new System.Text.StringBuilder(text.Length);
        foreach (char ch in text)
        {
            switch (_state)
            {
                case State.Text:
                    if (ch == '\x1b') _state = State.Escape;
                    else result.Append(ch);
                    break;

                case State.Escape:
                    if (ch == '[') _state = State.Csi;
                    else if (ch == ']') _state = State.Osc;
                    else if (ch is 'P' or 'X' or '^' or '_') _state = State.Dcs;
                    else if (ch == '\x1b') _state = State.Escape;
                    else _state = State.Text;
                    break;

                case State.Csi:
                    if (ch >= 0x40 && ch <= 0x7E) _state = State.Text;
                    else if (ch == '\x1b') _state = State.Escape;
                    break;

                case State.Osc:
                    if (ch == '\a') _state = State.Text;
                    else if (ch == '\x1b') _state = State.OscEscape;
                    break;

                case State.OscEscape:
                    _state = ch == '\\' ? State.Text : State.Osc;
                    break;

                case State.Dcs:
                    if (ch == '\x1b') _state = State.DcsEscape;
                    else if (ch == '\a') _state = State.Text;
                    break;

                case State.DcsEscape:
                    _state = ch == '\\' ? State.Text : State.Dcs;
                    break;
            }
        }

        return result.ToString();
    }
}
