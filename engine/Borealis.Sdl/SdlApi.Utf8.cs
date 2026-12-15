namespace Borealis.Sdl;

internal static unsafe partial class SdlApi
{
	internal static bool SetWindowTitleUtf8( nint window, byte* title ) => Calls.SetWindowTitle( window, title ) != 0;
}
