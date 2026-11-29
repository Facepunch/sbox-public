using System;
using System.Threading;

namespace Sandbox;

public static partial class SandboxToolExtensions
{
	/// <summary>
	/// Raised when the local Steam account's Workshop subscriptions change.
	/// </summary>
	public static event Action WorkshopSubscriptionsChanged
	{
		add => Storage.SubscriptionsChanged += value;
		remove => Storage.SubscriptionsChanged -= value;
	}

	/// <summary>
	/// Raised when Steam receives a new persona name for a Workshop author or another user.
	/// </summary>
	public static event Action<ulong> SteamPersonaNameChanged
	{
		add => Friend.NameChanged += value;
		remove => Friend.NameChanged -= value;
	}

	/// <summary>
	/// Subscribe or unsubscribe the editor user's account to this Workshop item.
	/// </summary>
	public static void SetSubscribed( this Storage.QueryItem item, bool subscribed )
	{
		if ( subscribed )
		{
			Storage.Subscribe( item.Id );
		}
		else
		{
			Storage.Unsubscribe( item.Id );
		}
	}

	/// <summary>
	/// Gets the editor user's vote, or null if the item is unrated or Steam is unavailable.
	/// </summary>
	public static Task<bool?> GetVoteAsync( this Storage.QueryItem item ) => Storage.GetVoteAsync( item.Id );

	/// <summary>
	/// Votes on the item and reports whether Steam accepted the vote.
	/// </summary>
	public static Task<bool> VoteAsync( this Storage.QueryItem item, bool up ) => Storage.SetVoteAsync( item.Id, up );

	/// <summary>
	/// Downloads the item to Steam's cache and returns its folder for editor importers.
	/// If an update fails, Steam may return an older installed folder along with the error.
	/// </summary>
	public static Task<(string Folder, string Error)> InstallToCacheAsync( this Storage.QueryItem item, Action<float> progress, CancellationToken token )
	{
		return Storage.InstallAsync( item.Id, progress is null ? null : info => progress( info.DownloadFraction ), token );
	}
}
