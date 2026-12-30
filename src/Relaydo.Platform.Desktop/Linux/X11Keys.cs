namespace Relaydo.Platform.Desktop.Linux;

/// DesktopInput uses Windows virtual keys for physical keys and UTF-16 for text.
/// Keep evdev (key positions) separate from XKB symbols (characters).
public static class X11Keys
{
    public static int Evdev(int virtualKey) => Key(virtualKey).Code;
    public static int Keysym(int virtualKey) => Key(virtualKey).Symbol;

    public static int Unicode(int codepoint) => codepoint switch
    {
        >= 0x20 and <= 0x7e or >= 0xa0 and <= 0xff => codepoint,
        >= 0x100 and <= 0xd7ff or >= 0xe000 and <= 0x10ffff => 0x01000000 | codepoint,
        _ => 0
    };

    private static (int Code, int Symbol) Key(int vk) => vk switch
    {
        8 => (14, 0xff08), 9 => (15, 0xff09), 13 => (28, 0xff0d),
        16 or 160 => (42, 0xffe1), 161 => (54, 0xffe2),     // Shift
        17 or 162 => (29, 0xffe3), 163 => (97, 0xffe4),     // Control
        18 or 164 => (56, 0xffe9), 165 => (100, 0xffea),    // Alt
        19 => (119, 0xff13), 20 => (58, 0xffe5), 27 => (1, 0xff1b),
        32 => (57, ' '),
        33 => (104, 0xff55), 34 => (109, 0xff56), 35 => (107, 0xff57), 36 => (102, 0xff50),
        37 => (105, 0xff51), 38 => (103, 0xff52), 39 => (106, 0xff53), 40 => (108, 0xff54),
        44 => (99, 0xff61), 45 => (110, 0xff63), 46 => (111, 0xffff),
        >= '0' and <= '9' => (vk == '0' ? 11 : vk - '1' + 2, vk),
        >= 'A' and <= 'Z' => (LetterCodes[vk - 'A'], vk + ('a' - 'A')),
        91 => (125, 0xffeb), 92 => (126, 0xffec), 93 => (127, 0xff67),
        >= 96 and <= 105 => (KeypadCodes[vk - 96], 0xffb0 + vk - 96),
        106 => (55, 0xffaa), 107 => (78, 0xffab), 108 => (121, 0xffac),
        109 => (74, 0xffad), 110 => (83, 0xffae), 111 => (98, 0xffaf),
        >= 112 and <= 123 => (vk <= 121 ? vk - 112 + 59 : vk - 122 + 87, 0xffbe + vk - 112),
        144 => (69, 0xff7f), 145 => (70, 0xff14),
        186 => (39, ';'), 187 => (13, '='), 188 => (51, ','), 189 => (12, '-'),
        190 => (52, '.'), 191 => (53, '/'), 192 => (41, 96), 219 => (26, '['),
        220 => (43, '\\'), 221 => (27, ']'), 222 => (40, '\''),
        _ => default
    };

    private static readonly byte[] LetterCodes =
        [30, 48, 46, 32, 18, 33, 34, 35, 23, 36, 37, 38, 50, 49, 24, 25, 16, 19, 31, 20, 22, 47, 17, 45, 21, 44];
    private static readonly byte[] KeypadCodes = [82, 79, 80, 81, 75, 76, 77, 71, 72, 73];
}
