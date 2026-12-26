using System;

namespace Sandbox;

/// <summary>
/// Utils for uploading to the Steam Workshop.
/// </summary>
static class WorkshopUtils
{
	static bool g_bNeedsLegalAgreement = false;

	/// <summary>
	/// Do we need to fill out the legal agreement in Steam?
	/// </summary>
	/// <returns></returns>
	public static bool NeedsLegalAgreement()
	{
		return g_bNeedsLegalAgreement;
	}

	/// <summary>
	/// Delete a folder we've built a workshop item's content in. They're built in .sbox, which isn't mounted -
	/// in the transient folder the resource and font watchers would load the copies and complain when they go.
	/// </summary>
	internal static void DeleteTemporaryFolder( string name )
	{
		if ( Editor.FileSystem.ProjectTemporary.DirectoryExists( name ) )
		{
			Editor.FileSystem.ProjectTemporary.DeleteDirectory( name, true );
		}
	}

	/// <summary>
	/// Upload a folder as the content of a workshop item, creating one if <paramref name="itemId"/>
	/// is 0. Returns the item id. Throws an <see cref="System.IO.IOException"/> saying why if Steam doesn't accept it.
	/// </summary>
	internal static async Task<ulong> Upload( ulong itemId, string contentFolder, bool microtransaction, Action<Storage.Publisher> configure, string changeNote = "" )
	{
		var item = await Storage.OpenPublisherAsync( itemId, microtransaction )
			?? throw new System.IO.IOException( "Couldn't create a workshop item. Check Steam is running and logged in." );

		configure?.Invoke( item );
		item.SetContentFile( contentFolder );

		await item.Submit( changeNote );

		g_bNeedsLegalAgreement = item.NeedsLegalAgreement;
		return item.ItemId;
	}
}
