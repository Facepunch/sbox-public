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
	/// is 0. Returns the item id, or 0 if it failed.
	/// </summary>
	internal static async Task<ulong> Upload( ulong itemId, string contentFolder, bool microtransaction, Action<Storage.Publisher> configure, string changeNote = "" )
	{
		var item = await Storage.OpenPublisherAsync( itemId, microtransaction );

		if ( item is null )
		{
			Log.Warning( $"Couldn't create a workshop item for {contentFolder}" );
			return 0;
		}

		configure?.Invoke( item );
		item.SetContentFile( contentFolder );

		var result = await item.Submit( changeNote );

		g_bNeedsLegalAgreement = item.NeedsLegalAgreement;

		if ( !result )
		{
			Log.Warning( $"Couldn't upload {contentFolder} to workshop item {item.ItemId}" );
			return 0;
		}

		return item.ItemId;
	}
}
