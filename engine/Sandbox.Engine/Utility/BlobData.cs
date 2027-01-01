namespace Sandbox;

/// <summary>
/// For <see cref="BlobData"/> types whose binary data reference other assets by resource path.
/// Ensures asset references in blobs are recognized by the resource compiler.
/// </summary>
public interface IBlobReferences
{
	/// <summary>
	/// Enumerate the resource paths (e.g. model paths) referenced by this blob.
	/// </summary>
	IEnumerable<string> GetReferencedResources();
}

/// <summary>
/// Base class for properties that should be serialized to binary format instead of JSON.
/// Used for large data structures that would be inefficient as JSON.
/// </summary>
public abstract class BlobData
{
	/// <summary>
	/// The version of this binary data format. Used for upgrade paths.
	/// </summary>
	public virtual int Version => 1;

	/// <summary>
	/// Serialize this object to binary format.
	/// </summary>
	public abstract void Serialize( ref Writer writer );

	/// <summary>
	/// Deserialize this object from binary format.
	/// </summary>
	public abstract void Deserialize( ref Reader reader );

	/// <summary>
	/// Optional upgrade path for old data versions. Called if the data version is older than current Version.
	/// </summary>
	public virtual void Upgrade( ref Reader reader, int fromVersion )
	{
		Deserialize( ref reader );
	}

	/// <summary>
	/// When true, loading keeps only this blob's bytes and <see cref="Deserialize"/> runs the first time
	/// <see cref="EnsureLoaded"/> is called. For large data that is loaded far more often than it's used.
	/// Subclasses must call <see cref="EnsureLoaded"/> before reading or writing their data. A blob that was
	/// never loaded saves the bytes it was loaded from.
	/// </summary>
	protected virtual bool LoadOnDemand => false;

	/// <summary>
	/// For <see cref="LoadOnDemand"/> blobs: called at load time with the stored data, so cheap metadata
	/// (like element counts) can be read without deserializing everything. Need not read to the end.
	/// </summary>
	protected virtual void ReadSummary( ref Reader reader ) { }

	/// <summary>
	/// Data back to this version waits like the current version's, and is kept for copies and snapshots as it was stored. Writing a file
	/// brings it up to date, so <see cref="Serialize"/> must call <see cref="EnsureLoaded"/>. Older data is upgraded as it loads.
	/// </summary>
	private protected virtual int OldestKeptVersion => Version;

	internal bool Keeps( int version ) => version >= OldestKeptVersion && version <= Version;

	/// <summary>
	/// False while a <see cref="LoadOnDemand"/> blob still holds its stored data undeserialized.
	/// </summary>
	protected bool IsLoaded => _pending is null;

	/// <summary>
	/// Deserializes the stored data of a <see cref="LoadOnDemand"/> blob if that hasn't happened yet.
	/// Cheap once loaded; safe to call from any thread.
	/// </summary>
	protected void EnsureLoaded()
	{
		if ( _pending is null )
			return;

		lock ( _pendingLock )
		{
			if ( _pending is { } data )
			{
				BlobDataSerializer.LoadInto( this, data );

				// Kept as its stored bytes: what they hold is what it loaded. Other threads can edit it once it isn't pending
				if ( _kept is { Hash: null } kept && ReferenceEquals( kept.Data, data ) )
					_kept = kept with { Hash = HashContent() };

				_pending = null;
			}
		}
	}

	volatile byte[] _pending;
	object _pendingLock;

	/// <summary>
	/// The stored data of a blob that hasn't been loaded yet - saving writes it back as is.
	/// </summary>
	internal byte[] PendingData => _pending;

	/// <summary>
	/// True for blobs whose data hashes far quicker than it serializes, like a terrain's compressed maps. They keep the
	/// bytes they were loaded from or last serialized to, and saves, creates and join snapshots take those while
	/// <see cref="HashContent"/> still matches instead of serializing the blob again. It must cover everything
	/// <see cref="Serialize"/> writes.
	/// </summary>
	private protected virtual bool HashesContent => false;

	// A live mesh already holds its geometry. Only keep the mounted reference and
	// fingerprint, and serialize again whenever the caller needs actual bytes.
	internal virtual bool ReferenceOnly => false;
	private protected Guid? StoredId => _kept?.Id;

	/// <summary>
	/// The data is where it is in the world, so a prefab can't have it for its instances, which are elsewhere.
	/// </summary>
	internal virtual bool InWorldSpace => false;

	/// <summary>
	/// There's nothing to save. It loads as null.
	/// </summary>
	internal virtual bool IsEmpty => false;

	/// <summary>
	/// The id of the data this should be, when that wasn't found. Whatever's written keeps referring to it, so it can still be put back.
	/// </summary>
	internal virtual Guid? MissingId => null;

	/// <summary>The data of <see cref="MissingId"/>, if it was found but can't be used. It's written as it is.</summary>
	internal virtual byte[] MissingData => null;

	/// <summary>
	/// Stored data that isn't what its id was made from doesn't load, for something that keeps its id instead. Others make what they can of it.
	/// </summary>
	private protected virtual bool RefusesDamaged => false;
	internal bool Refuses( Guid id, byte[] data ) => RefusesDamaged && BlobDataSerializer.IsDamaged( id, data );

	/// <summary>
	/// A hash of the data as it is now, for blobs that <see cref="HashesContent"/>. Called once the data is there, but before
	/// <see cref="IsLoaded"/> says so, so it mustn't call <see cref="EnsureLoaded"/>.
	/// </summary>
	private protected virtual ulong HashContent() => 0;

	internal sealed record KeptData( Guid Id, byte[] Data, ulong? Hash );

	volatile KeptData _kept;

	/// <summary>
	/// The kept bytes and the blob id they go by, if the data is still what they hold. See <see cref="HashesContent"/>.
	/// </summary>
	internal KeptData Unchanged
	{
		get
		{
			if ( !HashesContent || _kept is not { } kept )
				return null;

			// Not loaded yet, so its stored bytes are its data
			if ( _pending is { } pending )
				return ReferenceEquals( pending, kept.Data ) ? kept : null;

			return kept.Hash is { } hash && HashContent() == hash ? kept : null;
		}
	}

	internal void Keep( Guid id, byte[] data )
	{
		if ( !HashesContent )
			return;

		// A blob still waiting to load hashes once it has, see EnsureLoaded
		_kept = new KeptData( id, data, _pending is null ? HashContent() : null );
	}

	/// <summary>
	/// Keeps <paramref name="data"/> (version prefix + payload) to deserialize on first use, if this blob
	/// loads on demand and <see cref="Keeps"/> its version. Data that needs upgrading is loaded right away.
	/// </summary>
	internal bool TryDeferLoad( byte[] data )
	{
		if ( !LoadOnDemand )
			return false;

		var stream = ByteStream.CreateReader( data );
		try
		{
			int dataVersion = stream.Read<int>();
			if ( !Keeps( dataVersion ) )
				return false;

			_pendingLock = new object();
			_pending = data;

			var reader = new Reader { Stream = stream, DataVersion = dataVersion };
			ReadSummary( ref reader );
		}
		finally
		{
			stream.Dispose();
		}

		return true;
	}

	/// <summary>
	/// Context for writing binary blob data. Wraps ByteStream for allocation-free serialization.
	/// </summary>
	public ref struct Writer
	{
		/// <summary>
		/// The underlying byte stream.
		/// </summary>
		public ByteStream Stream;
	}

	/// <summary>
	/// Context for reading binary blob data. Wraps ByteStream for allocation-free deserialization.
	/// </summary>
	public ref struct Reader
	{
		/// <summary>
		/// The underlying byte stream.
		/// </summary>
		public ByteStream Stream;

		/// <summary>
		/// The version of the data being read.
		/// </summary>
		public int DataVersion;
	}

}

