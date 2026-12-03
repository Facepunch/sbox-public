using Borealis.Source2.Shaders;

namespace Sandbox;

/// <summary>
/// Render-thread cache keyed by the shader path a material names. Replacements take effect at frame handoff,
/// when materials and their cached paths can switch together.
/// </summary>
internal sealed class ShadersByPath
{
	readonly Dictionary<string, (ShaderFile Shader, bool MountDependent, bool Retry)> shaders = new( StringComparer.OrdinalIgnoreCase );

	// What forgotten paths had found, until they're looked up again
	readonly Dictionary<string, ShaderFile> forgotten = new( StringComparer.OrdinalIgnoreCase );

	// Paths that found another shader, keeping the one they had until the frame's handoff
	readonly Dictionary<string, Replacement> deferred = new( StringComparer.OrdinalIgnoreCase );
	long generation;
	(int, long) files;
	bool anyDependent;

	// Next retry in Environment.TickCount64 units. MaxValue means no retry is scheduled.
	long retryAt = long.MaxValue;

	/// <summary>A path's shader found again as another: the one its materials hold, and the one they take at the handoff.</summary>
	internal readonly record struct Replacement( string Path, ShaderFile Before, ShaderFile Now, bool MountDependent, bool Retry );

	/// <summary>Moves whenever what's kept is forgotten: what was resolved in an older version is resolved again.</summary>
	public int Version { get; private set; }

	/// <summary>A mount change invalidates misses and mount-dependent entries. A shader write invalidates all entries.</summary>
	public void Observe( (int, long) filesVersion, long filesGeneration )
	{
		if ( retryAt != long.MaxValue && Environment.TickCount64 >= retryAt )
		{
			retryAt = long.MaxValue;
			Forget( dependentOnly: true, retriesOnly: true );
		}

		if ( filesGeneration == generation && filesVersion == files ) return;
		var written = filesGeneration != generation;
		(generation, files) = (filesGeneration, filesVersion);
		if ( written ) Forget( dependentOnly: false, retriesOnly: false );
		else if ( anyDependent ) Forget( dependentOnly: true, retriesOnly: false );
	}

	void Forget( bool dependentOnly, bool retriesOnly )
	{
		if ( shaders.Count == 0 ) return;
		foreach ( var (path, kept) in shaders )
		{
			if ( retriesOnly ? !kept.Retry : dependentOnly && kept.Shader is not null && !kept.MountDependent ) continue;
			if ( kept.Shader is not null ) forgotten[path] = kept.Shader;
			shaders.Remove( path );
		}

		if ( !retriesOnly ) anyDependent = false;
		Version++;
	}

	/// <summary>The shader kept for <paramref name="path"/>; true with null for one not found.</summary>
	public bool TryGet( string path, out ShaderFile shader )
	{
		var found = shaders.TryGetValue( path, out var kept );
		shader = kept.Shader;
		return found;
	}

	/// <summary>Caches a lookup, including a miss. Returns the old shader when the path resolves to a replacement.</summary>
	public ShaderFile Set( string path, ShaderFile shader, bool mountDependent, bool retry = false )
	{
		shaders[path] = (shader, mountDependent, retry);
		anyDependent |= shader is null || mountDependent;
		if ( retry ) retryAt = Math.Min( retryAt, Environment.TickCount64 + 1000 );
		if ( forgotten.Count == 0 || shader is null || !forgotten.Remove( path, out var before ) ) return null;
		return ReferenceEquals( before, shader ) ? null : before;
	}

	/// <summary>Keeps the old shader available until the next handoff can update its materials.</summary>
	public void Defer( string path, ShaderFile before, ShaderFile now, bool mountDependent, bool retry = false )
	{
		shaders[path] = (before, mountDependent, retry);
		deferred[path] = new Replacement( path, before, now, mountDependent, retry );
	}

	/// <summary>Whether any path waits for the handoff (<see cref="Defer"/>).</summary>
	public bool AnyDeferred => deferred.Count > 0;

	/// <summary>The paths waiting for the handoff, handed over once: the caller moves their materials, then <see cref="Publish"/>es each.</summary>
	public Replacement[] TakeDeferred()
	{
		if ( deferred.Count == 0 ) return [];
		var taken = deferred.Values.ToArray();
		deferred.Clear();
		return taken;
	}

	/// <summary>Publishes a replacement after its materials have switched.</summary>
	public void Publish( Replacement replacement )
	{
		// If the path was invalidated during the handoff, remember which shader its materials hold for the next lookup.
		if ( !shaders.TryGetValue( replacement.Path, out var kept ) || !ReferenceEquals( kept.Shader, replacement.Before ) )
		{
			if ( forgotten.TryGetValue( replacement.Path, out var had ) && ReferenceEquals( had, replacement.Before ) ) forgotten[replacement.Path] = replacement.Now;
			return;
		}

		Set( replacement.Path, replacement.Now, replacement.MountDependent, replacement.Retry );
		Version++;
	}

	/// <summary>
	/// Invalidates all lookups but remembers shaders for replacement at handoff. Materials for paths matched by
	/// <paramref name="compiled"/> have already switched.
	/// </summary>
	public void Clear( Func<string, bool> compiled = null )
	{
		foreach ( var (path, kept) in shaders )
		{
			if ( kept.Shader is not null ) forgotten[path] = kept.Shader;
		}

		shaders.Clear();
		if ( compiled is not null )
		{
			foreach ( var path in forgotten.Keys ) if ( compiled( path ) ) forgotten.Remove( path );
			foreach ( var path in deferred.Keys ) if ( compiled( path ) ) deferred.Remove( path );
		}

		anyDependent = false;
		Version++;
	}
}
