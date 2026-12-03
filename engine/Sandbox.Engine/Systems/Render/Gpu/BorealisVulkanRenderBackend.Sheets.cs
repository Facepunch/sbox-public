using System.Runtime.InteropServices;

namespace Sandbox;

/// <summary>Stores sprite frame data in the texture read by sprite shaders.</summary>
internal sealed partial class BorealisVulkanRenderBackend
{
	Texture sheetCache;

	internal Texture SheetCacheTexture => sheetCache;

	void ReleaseSheets()
	{
		services.SheetCache = null;
		sheetCache?.Dispose();
		sheetCache = null;
		Sheets.Clear();
	}

	/// <summary>
	/// Upload queued sheet rows on the main thread before recording. Sprite systems can request rows from workers or during
	/// a block.
	/// </summary>
	void WriteSheets()
	{
		if ( Sheets.HasWrites )
		{
			sheetCache ??= Texture.Create( SheetCache.Width, SheetCache.Height, ImageFormat.RGBA16161616 ).WithName( "Borealis sheet cache" ).Finish();
			Sheets.TakeWrites( writeSheetRows ??= ( rows, row, height ) => sheetCache.Update( MemoryMarshal.AsBytes( rows.AsSpan() ), 0, row, SheetCache.Width, height ) );
		}

		// Refresh the view even without writes because the sheet cache can acquire a new backing.
		if ( sheetCache is null ) return;
		services.SheetCache = BorealisViewOf( sheetCache );
	}

	Action<ushort[], int, int> writeSheetRows;
}
