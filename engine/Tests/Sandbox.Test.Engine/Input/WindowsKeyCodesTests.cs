using NativeEngine;
using Sandbox.Engine;

namespace EngineTests;

[TestClass]
public class WindowsKeyCodesTests
{
	[TestMethod]
	public void PhysicalPositionsMapAsSdlDoes()
	{
		// PS/2 set 1 positions: W/A/S/D/Q/E are the same wherever the layout puts Z/Q/Cyrillic on them
		Assert.AreEqual( ButtonCode.KEY_W, KeyTranslation.ScanCodeToButtonCode( WindowsKeyCodes.ToScanCode( 0x11 ) ) );
		Assert.AreEqual( ButtonCode.KEY_A, KeyTranslation.ScanCodeToButtonCode( WindowsKeyCodes.ToScanCode( 0x1E ) ) );
		Assert.AreEqual( ButtonCode.KEY_S, KeyTranslation.ScanCodeToButtonCode( WindowsKeyCodes.ToScanCode( 0x1F ) ) );
		Assert.AreEqual( ButtonCode.KEY_D, KeyTranslation.ScanCodeToButtonCode( WindowsKeyCodes.ToScanCode( 0x20 ) ) );
		Assert.AreEqual( ButtonCode.KEY_Q, KeyTranslation.ScanCodeToButtonCode( WindowsKeyCodes.ToScanCode( 0x10 ) ) );
		Assert.AreEqual( ButtonCode.KEY_E, KeyTranslation.ScanCodeToButtonCode( WindowsKeyCodes.ToScanCode( 0x12 ) ) );
		Assert.AreEqual( ButtonCode.KEY_1, KeyTranslation.ScanCodeToButtonCode( WindowsKeyCodes.ToScanCode( 0x02 ) ) );
		Assert.AreEqual( ButtonCode.KEY_0, KeyTranslation.ScanCodeToButtonCode( WindowsKeyCodes.ToScanCode( 0x0B ) ) );
		Assert.AreEqual( ButtonCode.KEY_F1, KeyTranslation.ScanCodeToButtonCode( WindowsKeyCodes.ToScanCode( 0x3B ) ) );
		Assert.AreEqual( ButtonCode.KEY_F12, KeyTranslation.ScanCodeToButtonCode( WindowsKeyCodes.ToScanCode( 0x58 ) ) );
		Assert.AreEqual( ButtonCode.KEY_ESCAPE, KeyTranslation.ScanCodeToButtonCode( WindowsKeyCodes.ToScanCode( 0x01 ) ) );
		Assert.AreEqual( ButtonCode.KEY_LSHIFT, KeyTranslation.ScanCodeToButtonCode( WindowsKeyCodes.ToScanCode( 0x2A ) ) );
		Assert.AreEqual( ButtonCode.KEY_SPACE, KeyTranslation.ScanCodeToButtonCode( WindowsKeyCodes.ToScanCode( 0x39 ) ) );
		Assert.AreEqual( ButtonCode.KEY_LCONTROL, KeyTranslation.ScanCodeToButtonCode( WindowsKeyCodes.ToScanCode( 0x1D ) ) );
	}

	[TestMethod]
	public void ExtendedKeysUseThe0x100Flag()
	{
		Assert.AreEqual( ButtonCode.KEY_UP, KeyTranslation.ScanCodeToButtonCode( WindowsKeyCodes.ToScanCode( 0x148 ) ) );
		Assert.AreEqual( ButtonCode.KEY_LEFT, KeyTranslation.ScanCodeToButtonCode( WindowsKeyCodes.ToScanCode( 0x14B ) ) );
		Assert.AreEqual( ButtonCode.KEY_RCONTROL, KeyTranslation.ScanCodeToButtonCode( WindowsKeyCodes.ToScanCode( 0x11D ) ) );
		Assert.AreEqual( ButtonCode.KEY_RALT, KeyTranslation.ScanCodeToButtonCode( WindowsKeyCodes.ToScanCode( 0x138 ) ) );
		Assert.AreEqual( ButtonCode.KEY_PAD_ENTER, KeyTranslation.ScanCodeToButtonCode( WindowsKeyCodes.ToScanCode( 0x11C ) ) );
	}

	[TestMethod]
	public void UnknownScancodesReturnZero()
	{
		Assert.AreEqual( 0, WindowsKeyCodes.ToScanCode( 0 ) );
		Assert.AreEqual( 0, WindowsKeyCodes.ToScanCode( -1 ) );
		Assert.AreEqual( 0, WindowsKeyCodes.ToScanCode( 0x999 ) );
	}
}
