using Sandbox.Services;
using Sandbox.SteamApi;
using System.IO;
using System.Text.Json;

namespace Sandbox;

public static partial class Storage
{
	/// <summary>
	/// Opens an existing Workshop item for editing, or creates one when its ID is zero.
	/// </summary>
	internal static async Task<Publisher> OpenPublisherAsync( ulong itemId, bool microtransaction = false )
	{
		if ( itemId != 0 )
			return new Publisher( SteamNative.WorkshopUpdate.OpenCommunityItem( itemId ) );

		if ( !SteamClient.IsValid ) return null;

		var call = microtransaction
			? SteamNative.WorkshopUpdate.CreateMtxItem()
			: SteamNative.WorkshopUpdate.CreateCommunityItem();
		var item = await SteamCalls.GetResultAsync( call, SteamNative.WorkshopUpdate.GetCreatedItem );
		return item.IsNull ? null : new Publisher( item );
	}

	/// <summary>
	/// A class that can be used to update a workshop file.
	/// This is inaccessible in game. Instead, use the publisher modal.
	/// </summary>
	internal sealed class Publisher
	{
		readonly SteamNative.WorkshopUpdate native;
		string title;
		string description;
		string metadata;
		string contentFolder;
		string previewImage;
		int? visibility;
		readonly List<string> tags = [];
		readonly List<string> additionalPreviews = [];
		readonly List<KeyValuePair<string, string>> keyValues = [];

		WorkshopProgress progress;
		ulong progressFrame;

		internal Publisher( SteamNative.WorkshopUpdate native )
		{
			this.native = native;
		}

		~Publisher()
		{
			MainThread.QueueDispose( native );
		}

		/// <summary>
		/// The published file this update belongs to.
		/// </summary>
		public ulong ItemId => native.GetPublishedFileId();

		/// <summary>
		/// Whether Steam needs the publisher to accept the Workshop legal agreement.
		/// </summary>
		public bool NeedsLegalAgreement => native.NeedsLegalAgreement();

		/// <summary>
		/// Whether Steam accepted this update for submission.
		/// </summary>
		public bool IsPublishing { get; private set; }

		/// <summary>
		/// Whether the submission has finished.
		/// </summary>
		public bool IsFinished { get; private set; }

		WorkshopProgress Progress
		{
			get
			{
				if ( IsFinished ) return default;

				if ( progressFrame != Application.FrameCount )
				{
					progress = native.GetProgress();
					progressFrame = Application.FrameCount;
				}

				return progress;
			}
		}

		/// <summary>
		/// Upload progress from zero to one hundred.
		/// </summary>
		public float PercentComplete => IsFinished ? 100.0f : Progress.Percent;

		/// <summary>
		/// Steam's upload fraction, or null until Steam reports a total or finishes the upload.
		/// </summary>
		internal float? UploadFraction => IsFinished || Status == UpdateStatus.CommittingChanges || BytesTotal > 0 ? PercentComplete / 100f : null;

		/// <summary>
		/// Bytes Steam has processed in the current upload stage.
		/// </summary>
		public ulong BytesProcessed => Progress.BytesProcessed;

		/// <summary>
		/// Total bytes Steam expects to process in the current upload stage.
		/// </summary>
		public ulong BytesTotal => Progress.BytesTotal;

		/// <summary>
		/// Steam's EItemUpdateStatus - what the upload's doing right now
		/// </summary>
		public enum UpdateStatus
		{
			Invalid,
			PreparingConfig,
			PreparingContent,
			UploadingContent,
			UploadingPreviewFile,
			CommittingChanges
		}

		/// <summary>
		/// The current upload stage reported by Steam.
		/// </summary>
		public UpdateStatus Status => Progress.Status;

		/// <summary>
		/// Set the item's display title. Steam requires a nonempty title.
		/// </summary>
		public void SetTitle( string value )
		{
			if ( !string.IsNullOrEmpty( value ) ) title = value;
		}

		/// <summary>
		/// Set or clear the Workshop description.
		/// </summary>
		public void SetDescription( string value ) => description = value ?? description;

		/// <summary>
		/// Set the item's main preview image from a local file.
		/// </summary>
		public void SetPreviewImage( string value )
		{
			if ( !string.IsNullOrEmpty( value ) ) previewImage = value;
		}

		/// <summary>
		/// Append a local image after the main preview.
		/// </summary>
		public void AddPreviewImage( string value )
		{
			if ( !string.IsNullOrEmpty( value ) ) additionalPreviews.Add( value );
		}

		/// <summary>
		/// Add a value to a Workshop key. A key can have multiple values.
		/// </summary>
		public void SetKeyValue( string key, string value )
		{
			if ( !string.IsNullOrEmpty( key ) ) keyValues.Add( new( key, value ?? "" ) );
		}

		/// <summary>
		/// Remove existing values for this key. Steam receives removals and additions in call order.
		/// </summary>
		public void RemoveKeyValues( string key )
		{
			if ( !string.IsNullOrEmpty( key ) ) keyValues.Add( new( key, null ) );
		}

		/// <summary>
		/// Append a Workshop tag, up to the publisher's 32-tag limit.
		/// </summary>
		public void SetTag( string tag )
		{
			if ( !string.IsNullOrEmpty( tag ) && tags.Count < 32 ) tags.Add( tag );
		}

		/// <summary>
		/// Set the local folder containing the files to publish.
		/// </summary>
		public void SetContentFile( string fullPath )
		{
			if ( !string.IsNullOrEmpty( fullPath ) ) contentFolder = fullPath;
		}

		/// <summary>
		/// Set or clear the item's metadata.
		/// </summary>
		public void SetMetaData( string value ) => metadata = value ?? metadata;

		/// <summary>
		/// Set who can see the item after submission.
		/// </summary>
		public void SetVisibility( Visibility value ) => visibility = (int)value;

		/// <summary>
		/// Add or remove a required Workshop item, throwing if Steam rejects the change.
		/// </summary>
		internal async Task ChangeDependency( ulong dependency, bool add )
		{
			var call = SteamClient.IsValid ? native.ChangeDependency( dependency, add ) : 0;
			if ( call == 0 )
				throw new InvalidOperationException( "Couldn't start the Workshop dependency update." );

			var result = await SteamCalls.GetResultAsync( call, handle => SteamNative.WorkshopUpdate.GetDependencyResult( handle, add ), fallback: Result.IOFailure );
			if ( result != Result.OK )
				throw new InvalidOperationException( $"Couldn't {(add ? "add" : "remove")} Workshop dependency {dependency} on item {ItemId}: {result}." );

			await RefreshChangedItemsAsync( [ItemId] );
		}

		/// <summary>
		/// Submit the item update and wait for Steam's result. Throws an <see cref="IOException"/> saying why if Steam
		/// doesn't accept it.
		/// </summary>
		public async Task Submit( string changeNotes = "" )
		{
			if ( IsPublishing )
				throw new InvalidOperationException( $"Workshop item {ItemId} is already being submitted." );

			if ( !SteamClient.IsValid )
				throw Rejected( Result.NotLoggedOn );

			var update = JsonSerializer.Serialize( new { title, description, metadata, contentFolder, previewImage, visibility, tags, additionalPreviews, keyValues } );
			var call = native.Submit( update, changeNotes );
			if ( call == 0 )
				throw Rejected( Result.Fail );

			IsPublishing = true;
			var result = await SteamCalls.GetResultAsync( call, native.GetSubmitResult, fallback: Result.IOFailure );
			IsFinished = true;
			if ( result != Result.OK )
				throw Rejected( result );

			await RefreshChangedItemsAsync( [ItemId] );
		}

		IOException Rejected( Result result ) => new( $"Steam didn't accept the upload to workshop item {ItemId} ({result}). {Reason( result )}" );

		/// <summary>
		/// What a SubmitItemUpdate result means, from the Steamworks docs for SubmitItemUpdateResult_t and CreateItemResult_t
		/// </summary>
		static string Reason( Result result ) => result switch
		{
			Result.NotLoggedOn or Result.NoConnection => "Steam isn't running, or isn't logged in.",
			Result.IOFailure => "Lost contact with Steam before it answered. Try again.",
			Result.Timeout or Result.RemoteCallFailed => "Steam didn't answer in time. Try again.",
			Result.ServiceUnavailable => "The Workshop service is unavailable. Try again later.",
			Result.InvalidParam => "Steam rejected the request - the app ID doesn't match the item's, or the preview image is under 16 bytes.",
			Result.AccessDenied => "Steam denied access. The account might not own s&box, or might not be allowed to change this item.",
			Result.FileNotFound => "Steam couldn't find the item, its preview image or the files to upload. The item might have been deleted.",
			Result.ItemDeleted => "The item has been deleted.",
			Result.LockingFailed => "Steam couldn't lock the item. Another upload to it might still be running.",
			Result.LimitExceeded => "The preview image is 1 MB or bigger, or the account's Steam Cloud is full.",
			Result.InsufficientPrivilege => "The account is restricted from uploading (a Workshop ban, account lock or community ban). Only Steam Support can lift it.",
			Result.Banned => "The account is banned from uploading to this Workshop.",
			Result.ServiceReadOnly => "Steam blocks uploads for a while after a password or email change.",
			Result.DuplicateName => "The account already has a workshop item with this name.",
			_ => "Steam didn't say why.",
		};
	}
}
