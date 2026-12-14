using Sandbox.Utility;
using NativeEngine;
namespace Sandbox.Engine;

internal static class EngineCursorLoader
{
	internal static bool LoadCursorFromFile( string path, string name, int hotX, int hotY )
	{
		if ( SdlCursors.HasUserCursor( name ) ) return true;
		var native = FloatBitMap_t.Create();
		using var bitmap = new FloatBitmap( native );
		if ( !native.LoadFromFile( path, FBMGammaType_t.FBM_GAMMA_LINEAR ) ) return false;
		var pixels = bitmap.EncodeTo( ImageFormat.RGBA8888 );
		return pixels is not null && SdlCursors.CreateCursor( name, pixels, bitmap.Width, bitmap.Height, hotX, hotY );
	}

}
