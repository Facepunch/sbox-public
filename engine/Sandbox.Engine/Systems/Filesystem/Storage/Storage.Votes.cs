using Sandbox.SteamApi;
using System.Threading;

namespace Sandbox;

public static partial class Storage
{
	/// <summary>
	/// How the user's voted on this item - true for up, false for down, null if they haven't. Null too if Steam couldn't be asked.
	/// </summary>
	internal static async Task<bool?> GetVoteAsync( ulong id, CancellationToken token = default )
	{
		if ( id == 0 ) return null;

		var call = SteamNative.Workshop.GetVote( id );
		var vote = await SteamCalls.GetResultAsync( call, SteamNative.Workshop.GetVoteResult, token );
		return vote switch
		{
			WorkshopVote.Up => true,
			WorkshopVote.Down => false,
			_ => null
		};
	}

	/// <summary>
	/// Vote this item up or down. False if Steam didn't take it.
	/// </summary>
	internal static async Task<bool> SetVoteAsync( ulong id, bool up, CancellationToken token = default )
	{
		if ( id == 0 || !SteamClient.IsValid ) return false;

		var call = SteamNative.Workshop.SetVote( id, up );
		if ( call == 0 ) return false;

		var result = await SteamCalls.GetResultAsync( call, SteamNative.Workshop.GetVoteUpdateResult, token, Result.IOFailure );
		if ( result != Result.OK )
		{
			Log.Warning( $"Steam didn't take the vote on workshop item {id} (result {result})" );
			return false;
		}

		await RefreshChangedItemsAsync( [id] );
		return true;
	}

	/// <summary>
	/// Add this item to the user's favourites, or take it off. False if Steam didn't take it.
	/// </summary>
	internal static async Task<bool> SetFavouriteAsync( ulong id, bool favourite, CancellationToken token = default )
	{
		if ( id == 0 || !SteamClient.IsValid ) return false;

		var call = SteamNative.Workshop.SetFavourite( id, favourite );
		if ( call == 0 ) return false;

		var result = await SteamCalls.GetResultAsync( call, SteamNative.Workshop.GetFavouriteUpdateResult, token, Result.IOFailure );
		if ( result != Result.OK )
		{
			Log.Warning( $"Steam didn't {(favourite ? "favourite" : "unfavourite")} workshop item {id} (result {result})" );
			return false;
		}

		await RefreshChangedItemsAsync( [id] );
		return true;
	}
}
