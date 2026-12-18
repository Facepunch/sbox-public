using System;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace Editor;

/// <summary>
/// Submits one reviewed folder to a Steam community item and remembers its confirmed link.
/// </summary>
public sealed class AssetPackPublisher
{
	/// <summary>
	/// Edited item fields and the tags currently reported by Steam.
	/// </summary>
	public sealed record Details( string Title, string Description, Storage.Visibility? Visibility, byte[] Preview, string ChangeNote, IReadOnlyList<string> Tags );

	internal delegate Task<ulong> SubmitItem( ulong id, string content, string preview, Details details, Action<ulong> allocated, CancellationToken cancel );

	readonly string folder;
	readonly string temporary;
	// This local marker travels with the folder. Asset packs already exclude #local.json files.
	readonly string markerPath;
	Guid? attemptId;
	string ReceiptPath => Path.Combine( temporary, "workshop", "links", $"{attemptId:N}.json" );
	readonly Func<string, ulong> readId;
	readonly Action<string, ulong> writeId;
	readonly SubmitItem submit;
	readonly AssetPackKind kind;
	readonly ulong originalId;
	Receipt receipt;
	Storage.Publisher item;

	sealed record Receipt( ulong Id, bool Submitted );

	/// <summary>
	/// Whether this publisher submits an asset pack or an editor pack.
	/// </summary>
	public AssetPackKind Kind => kind;

	/// <summary>
	/// The linked or reserved Workshop item, including a new item whose first upload needs retrying.
	/// </summary>
	public ulong ItemId { get; private set; }

	/// <summary>
	/// Steam accepted the content and only the local link still needs saving.
	/// </summary>
	public bool NeedsLink => receipt?.Submitted == true;

	/// <summary>
	/// A reserved item still needs its first successful submission.
	/// </summary>
	public bool FirstSubmission => ItemId == 0 || receipt is { Submitted: false };

	/// <summary>
	/// Whether Steam is processing this attempt. Once submitted, wait for its result before cleaning up.
	/// </summary>
	public bool Submitting => item is not null;

	/// <summary>
	/// Steam's upload fraction, or null while preparing the files.
	/// </summary>
	public float? Progress => item?.UploadFraction;

	/// <summary>
	/// Opens the folder's item, recovering a previous interrupted submission from the project temporary directory.
	/// </summary>
	public AssetPackPublisher( string folder, string temporary, Func<string, ulong> readId, Action<string, ulong> writeId, AssetPackKind kind = AssetPackKind.AssetPack )
		: this( folder, temporary, readId, writeId, null, kind )
	{
	}

	internal AssetPackPublisher( string folder, string temporary, Func<string, ulong> readId, Action<string, ulong> writeId, SubmitItem submit, AssetPackKind kind = AssetPackKind.AssetPack )
	{
		this.folder = Path.GetFullPath( folder );
		this.temporary = temporary;
		this.readId = readId;
		this.writeId = writeId;
		this.submit = submit ?? SubmitToSteam;
		this.kind = kind;
		originalId = readId( folder );
		markerPath = Path.Combine( this.folder, ".workshop#local.json" );
		attemptId = ReadAttemptId();
		if ( attemptId.HasValue ) receipt = ReadReceipt();
		ItemId = receipt?.Id ?? originalId;
	}

	/// <summary>
	/// Explicitly choose a new item for this copy. The original link remains until Steam accepts the new upload.
	/// </summary>
	public void PublishAsNew()
	{
		if ( NeedsLink ) throw new InvalidOperationException( $"Finish linking Workshop item {ItemId} first." );
		ItemId = 0;
	}

	Guid? ReadAttemptId() => File.Exists( markerPath ) ? JsonSerializer.Deserialize<Guid>( File.ReadAllText( markerPath ) ) : null;

	Receipt ReadReceipt() => File.Exists( ReceiptPath ) ? JsonSerializer.Deserialize<Receipt>( File.ReadAllText( ReceiptPath ) ) : null;

	// Establish the recoverable identity before Steam can allocate an item. Simultaneous publishers use the winning marker.
	Guid OpenAttempt()
	{
		if ( ReadAttemptId() is { } existing ) return existing;

		var id = Guid.NewGuid();
		var temporaryMarker = Path.Combine( folder, $".workshop-{id:N}#local.json" );
		try
		{
			File.WriteAllText( temporaryMarker, JsonSerializer.Serialize( id ) );
			try
			{
				File.Move( temporaryMarker, markerPath );
				return id;
			}
			catch ( IOException ) when ( File.Exists( markerPath ) )
			{
				return ReadAttemptId() ?? throw new IOException( "The pending Workshop upload changed. Reopen the publisher." );
			}
		}
		finally
		{
			File.Delete( temporaryMarker );
		}
	}

	void Remember( ulong id, bool submitted )
	{
		ItemId = id;
		receipt = new( id, submitted );
		var temp = ReceiptPath + ".tmp";
		File.WriteAllText( temp, JsonSerializer.Serialize( receipt ) );
		File.Move( temp, ReceiptPath, true );
	}

	/// <summary>
	/// Stages the reviewed content, submits it, then saves the link. A link-save retry performs only the last step.
	/// </summary>
	public async Task PublishAsync( WorkshopContent content, Details details, CancellationToken cancel )
	{
		cancel.ThrowIfCancellationRequested();
		attemptId ??= OpenAttempt();
		Directory.CreateDirectory( Path.GetDirectoryName( ReceiptPath ) );
		using var lease = new FileStream( ReceiptPath + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose );
		if ( ReadAttemptId() != attemptId || ReadReceipt() != receipt )
			throw new IOException( "Another attempt changed the pending Workshop item. Reopen the publisher to continue." );

		var linked = readId( folder );
		if ( linked != originalId && linked != ItemId )
			throw new IOException( "The folder's Workshop link changed. Reopen the publisher to review the target." );

		if ( !NeedsLink )
		{
			var tags = details.Tags;
			if ( !FirstSubmission && tags is null )
				throw new InvalidOperationException( "Read the linked item's tags before publishing." );

			var requiredTag = kind.Tag();
			if ( tags?.Contains( requiredTag, StringComparer.OrdinalIgnoreCase ) == true )
			{
				tags = null;
			}
			else
			{
				tags = new[] { requiredTag }.Concat( tags ?? [] ).Distinct( StringComparer.OrdinalIgnoreCase ).ToArray();
				if ( tags.Count > 32 ) throw new InvalidOperationException( $"Remove a Workshop tag to make room for {requiredTag}." );
			}

			details = details with { Tags = tags, Visibility = details.Visibility ?? (FirstSubmission ? Storage.Visibility.Unlisted : null) };

			var attempt = Path.Combine( temporary, "workshop", Guid.NewGuid().ToString( "N" ) );
			var stagedFolder = Path.Combine( attempt, "content" );
			Directory.CreateDirectory( stagedFolder );
			try
			{
				await content.StageAsync( stagedFolder, cancel );
				string preview = null;
				if ( details.Preview is not null )
				{
					preview = Path.Combine( attempt, "preview.jpg" );
					var bytes = ProjectPublisher.FitPreviewImage( details.Preview, true ) ?? throw new IOException( "Couldn't read the preview image." );
					await File.WriteAllBytesAsync( preview, bytes, cancel );
				}

				cancel.ThrowIfCancellationRequested();
				var id = await submit( ItemId, stagedFolder, preview, details, id => Remember( id, false ), cancel );
				if ( id == 0 ) throw new IOException( $"Steam didn't accept the upload to Workshop item {ItemId}." );
				if ( item?.NeedsLegalAgreement == true ) ProjectPublisher.PromptLegalAgreement( id );
				if ( id == linked && receipt is null )
				{
					if ( ReadAttemptId() == attemptId ) File.Delete( markerPath );
					attemptId = null;
					return;
				}
				Remember( id, true );
			}
			finally
			{
				item = null;
				Directory.Delete( attempt, true );
			}
		}

		try
		{
			if ( ReadAttemptId() != attemptId )
				throw new IOException( "Reopen the folder at its current location to finish linking it." );

			writeId( folder, ItemId );
			File.Delete( ReceiptPath );
			File.Delete( markerPath );
			receipt = null;
			attemptId = null;
		}
		catch ( Exception e )
		{
			throw new IOException( $"Published Workshop item {ItemId}. Couldn't save its link: {e.Message}", e );
		}
	}

	Task<ulong> SubmitToSteam( ulong id, string content, string preview, Details details, Action<ulong> allocated, CancellationToken cancel )
	{
		return WorkshopUtils.Upload( id, content, false, update =>
		{
			item = update;
			if ( id == 0 ) allocated( item.ItemId );
			cancel.ThrowIfCancellationRequested();
			item.SetTitle( details.Title );
			item.SetDescription( details.Description );
			if ( details.Visibility is { } visibility ) item.SetVisibility( visibility );
			if ( details.Tags is not null )
			{
				foreach ( var tag in details.Tags ) item.SetTag( tag );
			}

			item.SetPreviewImage( preview );
		}, details.ChangeNote );
	}
}
