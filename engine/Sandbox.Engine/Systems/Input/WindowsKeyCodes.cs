namespace Sandbox.Engine;

/// <summary>
/// Windows key codes (PS/2 set 1 scancodes as Qt reports them in
/// <c>QKeyEvent::nativeScanCode</c>, with the <c>0x100</c> bit set for E0 extended keys)
/// as SDL scancodes: SDL's own table, for the keys
/// <see cref="KeyTranslation.ScanCodeToButtonCode"/> knows. They name the key's place on
/// the keyboard, not what it types, so they don't change with the active layout.
/// </summary>
internal static class WindowsKeyCodes
{
	/// <summary>The SDL scancode Windows (via Qt) reports for this scancode, or zero.</summary>
	internal static int ToScanCode( int key ) => key switch
	{
		0x01 => 41, // Esc
		>= 0x02 and <= 0x0B => key - 2 + 30, // 1 .. 0
		0x0C => 45, // Minus
		0x0D => 46, // Equal
		0x0E => 42, // Backspace
		0x0F => 43, // Tab
		0x10 => 20, // Q
		0x11 => 26, // W
		0x12 => 8, // E
		0x13 => 21, // R
		0x14 => 23, // T
		0x15 => 28, // Y
		0x16 => 24, // U
		0x17 => 12, // I
		0x18 => 18, // O
		0x19 => 19, // P
		0x1A => 47, // [
		0x1B => 48, // ]
		0x1C => 40, // Enter
		0x1D => 224, // LCtrl
		0x1E => 4, // A
		0x1F => 22, // S
		0x20 => 7, // D
		0x21 => 9, // F
		0x22 => 10, // G
		0x23 => 11, // H
		0x24 => 13, // J
		0x25 => 14, // K
		0x26 => 15, // L
		0x27 => 51, // ;
		0x28 => 52, // '
		0x29 => 53, // `
		0x2A => 225, // LShift
		0x2B => 49, // \
		0x2C => 29, // Z
		0x2D => 27, // X
		0x2E => 6, // C
		0x2F => 25, // V
		0x30 => 5, // B
		0x31 => 17, // N
		0x32 => 16, // M
		0x33 => 54, // ,
		0x34 => 55, // .
		0x35 => 56, // /
		0x36 => 229, // RShift
		0x37 => 85, // KP *
		0x38 => 226, // LAlt
		0x39 => 44, // Space
		0x3A => 57, // CapsLock
		>= 0x3B and <= 0x44 => key - 0x3B + 58, // F1 .. F10
		0x45 => 83, // NumLock
		0x46 => 71, // ScrollLock
		0x47 => 95, // KP 7
		0x48 => 96, // KP 8
		0x49 => 97, // KP 9
		0x4A => 86, // KP -
		0x4B => 92, // KP 4
		0x4C => 93, // KP 5
		0x4D => 94, // KP 6
		0x4E => 87, // KP +
		0x4F => 89, // KP 1
		0x50 => 90, // KP 2
		0x51 => 91, // KP 3
		0x52 => 98, // KP 0
		0x53 => 99, // KP .
		0x56 => 100, // 102nd key (NonUS \)
		0x57 => 68, // F11
		0x58 => 69, // F12
					// E0 extended keys have the 0x100 bit set on top of the base scancode
		0x11C => 88, // KP Enter
		0x11D => 228, // RCtrl
		0x135 => 84, // KP /
		0x137 => 70, // PrintScreen
		0x138 => 230, // RAlt
		0x147 => 74, // Home
		0x148 => 82, // Up
		0x149 => 75, // PageUp
		0x14B => 80, // Left
		0x14D => 79, // Right
		0x14F => 77, // End
		0x150 => 81, // Down
		0x151 => 78, // PageDown
		0x152 => 73, // Insert
		0x153 => 76, // Delete
		0x15B => 227, // LGUI
		0x15C => 231, // RGUI
		0x15D => 101, // App
		_ => 0
	};
}
