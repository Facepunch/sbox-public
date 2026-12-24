namespace Sandbox;

public partial class Material
{
	/// <summary>
	/// Gets the underlying shader name for this material.
	/// </summary>
	// As code gave it, else as its compiled file names it; the material system only for one with no file to read (no
	// Borealis.Vulkan content, an error material)
	public string ShaderName
	{
		get
		{
			if ( _shaderName is not null ) return _shaderName;
			_shaderName = ShaderNameFromCode ?? FileShaderName( ShaderServices.Content(), FilePath, reread: _reloaded ) ?? Backing?.GetString( "shader", "invalid" ) ?? "invalid";
			_reloaded = false;
			return _shaderName;
		}
	}

	string _shaderName;

	// Reloaded since its name was last worked out: its file is read again
	bool _reloaded;

	// The shader each compiled material file names, by the file's path
	static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> fileShaders = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// The shader a material's compiled file names (<c>m_shaderName</c>, as the material system's <c>"shader"</c> holds it),
	/// read once per file, again with <paramref name="reread"/> (it was reloaded); null when there's no file of it to read.
	/// </summary>
	internal static string FileShaderName( Borealis.Content.ContentFiles content, string path, bool reread )
	{
		if ( string.IsNullOrEmpty( path ) || content is null ) return null;
		if ( !reread && fileShaders.TryGetValue( path, out var known ) ) return known;

		string shader = null;
		try
		{
			if ( content.TryRead( path ) is { } data ) shader = MaterialServices.ReadShaderName( data );
		}
		catch ( Exception e ) when ( e is System.IO.InvalidDataException or System.IO.IOException )
		{
			// Unreadable: the material system's name for it
		}

		if ( shader is null ) fileShaders.TryRemove( path, out _ );
		else fileShaders[path] = shader;
		return shader;
	}

	/// <summary>
	/// Get thje first texture assigned to this material, if any.
	/// </summary>
	public Texture FirstTexture => Backing?.IsValid == true ? Backing.FirstTexture : SetInCode?.Values.OfType<Texture>().FirstOrDefault();

	// Made from an anonymous shader, which can't be loaded by the name the material has for it
	internal Shader anonymousShader;

	/// <summary>The shader <see cref="Shader"/> was last set to by code, as the material names it; null if never set.</summary>
	internal string ShaderSetInCode { get; private set; }

	/// <summary>
	/// The shader the material names as code gave it (made from a shader, or <see cref="Shader"/> set), without asking the
	/// material system; null when it's the one its compiled file names.
	/// </summary>
	internal string ShaderNameFromCode => anonymousShader?.ResourcePath ?? ShaderSetInCode ?? MadeFromShader;

	/// <summary>
	/// Gets the material's shader
	/// </summary>
	public Shader Shader
	{
		get
		{
			return anonymousShader ?? Shader.Load( ShaderName );
		}

		set
		{
			if ( value is { IsAnonymous: true } )
				throw new InvalidOperationException( "An anonymous shader can't be set by name, make the material with Material.Create( name, shader )" );

			BeforeSetInCode();
			anonymousShader = null;
			ShaderSetInCode = value?.ResourcePath ?? "invalid";
			if ( Backing?.IsValid == true ) Backing.Set( "shader", ShaderSetInCode );
			ShaderVersion++;
			_shaderName = null;
		}
	}

	/// <summary>
	/// Get texture parameter, by name
	/// </summary>
	// By the name asked, else by the other names Borealis fills a surface's field from (Color is g_tColor's): what code set
	// for the field first, then the file's
	public Texture GetTexture( string name )
	{
		if ( SetKey( name, true ) is { } key && SetInCode[key] is Texture fromCode ) return fromCode;
		if ( TextureNamed( name ) is { } exact ) return exact;
		if ( Backing?.IsValid == true && Backing.HasParam( name ) ) return null;
		foreach ( var other in OtherNames( name, true ) )
		{
			if ( TextureNamed( other ) is { } found ) return found;
		}

		return null;
	}

	Texture TextureNamed( string name )
	{
		if ( Backing?.IsValid != true ) return null;
		var texture = Backing.GetTexture( name );

		// Remember where it came from, for devices that read it from the material's file: a material's own texture has no path,
		// and one that has (the same file, once something loaded it by path) is still the material's; one already noted with the same origin isn't noted again: fog asks for the sky's cubemap every frame, and each
		// note boxed a new origin
		if ( texture is not null && !string.IsNullOrEmpty( ResourcePath ) )
		{
			var origin = new Texture.MaterialOrigin( ResourcePath, name );
			if ( !Texture.MaterialOrigins.TryGetValue( texture, out var known ) || known is not Texture.MaterialOrigin same || same != origin )
				Texture.MaterialOrigins.AddOrUpdate( texture, origin );
		}

		return texture;
	}

	/// <summary>
	/// Get Vector4 parameter, by name
	/// </summary>
	// By the name asked, else by the other names Borealis fills a surface's field from (RoughnessScaleFactor is
	// g_flRoughnessScaleFactor's): what code set for the field first, then the file's; zero where it has none
	public Vector4 GetVector4( string name ) => TryValue( name, out var value ) ? value : default;

	/// <summary>
	/// The value of <paramref name="name"/>'s field as Borealis fills it, before the shader's default: what code set for the
	/// field under any of its names (an int as itself), else the file's by the name, else by its other names. False when
	/// neither has one, where a surface's field takes its default.
	/// </summary>
	internal bool TryValue( string name, out Vector4 value )
	{
		if ( SetKey( name, false ) is { } key )
		{
			switch ( SetInCode[key] )
			{
				case Vector4 v: value = v; return true;
				case int i: value = new Vector4( i, 0, 0, 0 ); return true;
			}
		}

		if ( FileValue( name, out value ) ) return true;
		foreach ( var other in OtherNames( name, false ) )
		{
			if ( FileValue( other, out value ) ) return true;
		}

		return false;
	}

	/// <summary>
	/// <see cref="TryValue"/> as an int, exact where code set an int, rounded as Borealis rounds a float into an int field;
	/// a feature code set (<see cref="SetFeature"/>) first, as Borealis applies features over values.
	/// </summary>
	internal bool TryInt( string name, out int value )
	{
		if ( FeaturesSetInCode is not null && FeaturesSetInCode.TryGetValue( name, out value ) ) return true;
		if ( SetKey( name, false ) is { } key && SetInCode[key] is int exact )
		{
			value = exact;
			return true;
		}

		var found = TryValue( name, out var vector );
		value = found ? (int)MathF.Round( vector.x ) : 0;
		return found;
	}

	bool FileValue( string name, out Vector4 value )
	{
		if ( Backing?.IsValid != true ) { value = default; return false; }
		value = Backing.GetVector4( name );
		return value != default || Backing.HasParam( name );
	}

	static readonly string[] TexturePrefixes = ["g_t"], ValuePrefixes = ["g_fl", "g_f", "g_v", "g_n", "g_b"], Prefixes = ["g_t", "g_fl", "g_f", "g_v", "g_n", "g_b"];

	/// <summary>A parameter's name without its prefix (<see cref="Prefixes"/>, <c>Borealis.Backend.ConvertedMaterial</c>'s): the field's name.</summary>
	static ReadOnlySpan<char> Bare( string name )
	{
		foreach ( var prefix in Prefixes )
		{
			if ( name.Length > prefix.Length && name.StartsWith( prefix, StringComparison.Ordinal ) && char.IsUpper( name[prefix.Length] ) ) return name.AsSpan( prefix.Length );
		}

		return name;
	}

	static readonly System.Collections.Concurrent.ConcurrentDictionary<(string, bool), string[]> otherNames = new();

	/// <summary>
	/// The other names of <paramref name="name"/>'s field: its bare name and each prefixed form (textures' <c>g_t</c>, values'
	/// the rest), made once per name.
	/// </summary>
	static string[] OtherNames( string name, bool texture ) => otherNames.GetOrAdd( (name, texture), static key =>
	{
		var bare = Bare( key.Item1 ).ToString();
		var names = new List<string>();
		if ( bare != key.Item1 ) names.Add( bare );
		foreach ( var prefix in key.Item2 ? TexturePrefixes : ValuePrefixes )
		{
			if ( prefix + bare != key.Item1 ) names.Add( prefix + bare );
		}

		return [.. names];
	} );

	/// <summary>
	/// The key code set <paramref name="name"/>'s field under (<see cref="SetInCode"/>): the name, or another of the field's
	/// names holding the same kind (a texture, or a value), as Borealis fills one field from any of them; null when none.
	/// </summary>
	string SetKey( string name, bool texture )
	{
		if ( SetInCode is not Dictionary<string, object> set || set.Count == 0 ) return null;
		if ( set.TryGetValue( name, out var exact ) && exact is Texture == texture ) return name;
		var bare = Bare( name );
		foreach ( var (key, value) in set )
		{
			if ( value is Texture == texture && Bare( key ).Equals( bare, StringComparison.OrdinalIgnoreCase ) ) return key;
		}

		return null;
	}

	/// <summary>
	/// Get Color parameter, by name
	/// </summary>
	public Color GetColor( string name ) => GetVector4( name );

	/// <summary>
	/// Overrides/Sets an Vector4 within the material
	/// </summary>
	public unsafe bool Set( string param, Vector4 value )
	{
		if ( Backing?.IsValid == true ) Backing.Set( param, value );
		if ( Backing?.IsValid == true ) Backing.SetEdited( true );
		RememberValue( SetKey( param, false ) ?? param, value );
		return true;
	}

	/// <summary>
	/// Override/Sets texture parameter (Color, Normal, etc)
	/// </summary>
	// Null clears what code set for it: the file's texture, or the shader's default, draws again
	public unsafe bool Set( string param, Texture texture )
	{
		if ( texture is not null && !texture.IsValid ) return false;

		//
		// Legacy support for old style param names - 16/10/2025
		// Newer games should be putting the exact param name in
		//
		if ( MaterialServices.LegacyTextureNames() && !param.StartsWith( "g_t" ) )
		{
			param = $"g_t{param}";
		}

		if ( texture is null ) return ClearSet( param );

		// The material system holds no texture of it: what reads the material's textures (GetTexture, the drawing device) reads
		// what code set first
		if ( Backing?.IsValid == true ) Backing.SetEdited( true );
		RememberSet( SetKey( param, true ) ?? param, texture );
		return true;
	}

	/// <summary>
	/// What code set on this material (<see cref="Set(string, Vector4)"/>, <see cref="Set(string, Texture)"/>) by parameter:
	/// <see cref="Vector4"/>, <see cref="int"/> or <see cref="Texture"/> values, one key per field (<see cref="SetKey"/>), for devices that read the material's file and apply these over
	/// it. Replaced whole when a parameter is set for the first time or to another kind of value, so a reader on another
	/// thread enumerates one version; a value set again changes in its box (<see cref="RememberValue"/>). Null until something's set.
	/// </summary>
	internal IReadOnlyDictionary<string, object> SetInCode { get; private set; }

	/// <summary>Moves on with every <see cref="SetInCode"/> and <see cref="FeaturesSetInCode"/> change.</summary>
	internal int SetInCodeVersion { get; private set; }

	/// <summary>
	/// <see cref="RememberSet"/> for a value, without boxing it: one already set takes the new value in its box (code that
	/// animates a value sets it every frame), so only a value not set before makes the set again. A reader on another thread
	/// may see the new value before the version moves, which only makes it take the value a frame early.
	/// </summary>
	void RememberValue( string param, Vector4 value )
	{
		if ( SetInCode is not null && SetInCode.TryGetValue( param, out var current ) && current is Vector4 was )
		{
			if ( was == value ) return;
			BeforeSetInCode();
			System.Runtime.CompilerServices.Unsafe.Unbox<Vector4>( current ) = value;
			NoteSetInCode();
			return;
		}

		RememberSet( param, value );
	}

	/// <summary>
	/// <see cref="SetInCode"/> for a copy: the same values in boxes of its own, as <see cref="RememberValue"/> changes a box in
	/// place.
	/// </summary>
	static IReadOnlyDictionary<string, object> CopySetInCode( IReadOnlyDictionary<string, object> set )
	{
		if ( set is null ) return null;
		var copy = new Dictionary<string, object>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (name, value) in set ) copy[name] = value switch { Vector4 v => v, int i => i, _ => value };
		return copy;
	}

	void RememberSet( string param, object value )
	{
		// The same value again (a component setting it every frame) changes nothing a device holds
		if ( SetInCode is not null && SetInCode.TryGetValue( param, out var current ) && Equals( current, value ) ) return;
		BeforeSetInCode();

		var values = SetInCode is null ? new Dictionary<string, object>( StringComparer.OrdinalIgnoreCase ) : new Dictionary<string, object>( SetInCode, StringComparer.OrdinalIgnoreCase );
		values[param] = value;
		SetInCode = values;
		NoteSetInCode();
	}

	/// <summary>
	/// Forget the texture code set for <paramref name="param"/>'s field, under whichever of its names: devices that hold the
	/// material put its own texture back where they see it gone (<see cref="SetInCodeChanged"/>).
	/// </summary>
	bool ClearSet( string param )
	{
		if ( SetKey( param, true ) is not { } key ) return true;
		BeforeSetInCode();
		var values = new Dictionary<string, object>( SetInCode, StringComparer.OrdinalIgnoreCase );
		values.Remove( key );
		SetInCode = values.Count > 0 ? values : null;
		NoteSetInCode();
		return true;
	}

	/// <summary>
	/// <see cref="RememberValue"/> for an int, kept as an int so devices write an int field exactly: one already set takes
	/// the new value in its box.
	/// </summary>
	void RememberInt( string param, int value )
	{
		if ( SetInCode is not null && SetInCode.TryGetValue( param, out var current ) && current is int was )
		{
			if ( was == value ) return;
			BeforeSetInCode();
			System.Runtime.CompilerServices.Unsafe.Unbox<int>( current ) = value;
			NoteSetInCode();
			return;
		}

		RememberSet( param, value );
	}

	/// <summary>
	/// A game draw queued to go GPU-driven draws with this material (<c>BorealisVulkanRenderBackend.GameDraws</c>): code changing it
	/// first draws the queue (<see cref="ChangingQueued"/>), so the draw has the values it was made with.
	/// </summary>
	internal bool QueuedRead;

	/// <summary>Draws the queue a change to a <see cref="QueuedRead"/> material would change.</summary>
	internal static Action ChangingQueued;

	void BeforeSetInCode()
	{
		if ( QueuedRead ) ChangingQueued?.Invoke();
	}

	/// <summary>Moves <see cref="SetInCodeVersion"/> on and tells <see cref="SetInCodeChanged"/>.</summary>
	void NoteSetInCode()
	{
		SetInCodeVersion++;
		SetInCodeChanged?.Invoke( this );
	}

	/// <summary>
	/// Told when code sets a value or a feature on a material (<see cref="SetInCode"/>, <see cref="FeaturesSetInCode"/>): a
	/// device's copy of it follows.
	/// </summary>
	internal static Action<Material> SetInCodeChanged;

	/// <summary>
	/// Whether code made or changed this material (<see cref="MadeFromShader"/>, <see cref="ShaderSetInCode"/>,
	/// <see cref="SetInCode"/>, <see cref="FeaturesSetInCode"/>): a device can't draw it from its file alone.
	/// </summary>
	internal bool ChangedInCode => MadeFromShader is not null || ShaderSetInCode is not null || SetInCode is { Count: > 0 } || FeaturesSetInCode is { Count: > 0 };

	/// <summary>
	/// Overrides/Sets an color within the material as a color value within the material
	/// </summary>
	public bool Set( string param, Color value ) => Set( param, new Vector4( value ) );

	/// <summary>
	/// Overrides/Sets an Vector3 within the material
	/// </summary>
	public bool Set( string param, Vector3 value ) => Set( param, new Vector4( value, 0.0f ) );

	/// <summary>
	/// Overrides/Sets an Vector2 within the material
	/// </summary>
	public bool Set( string param, Vector2 value ) => Set( param, new Vector4( value.x, value.y, 0.0f, 0.0f ) );

	/// <summary>
	/// Overrides/Sets an float within the material
	/// </summary>
	public bool Set( string param, float value ) => Set( param, new Vector4( value, 0.0f, 0.0f, 0.0f ) );

	/// <summary>
	/// Overrides/Sets an int within the material
	/// </summary>
	// Kept as an int (SetInCode), which devices write into an int field exactly; the material system has the float of it
	public bool Set( string param, int value )
	{
		if ( Backing?.IsValid == true ) Backing.Set( param, new Vector4( value, 0.0f, 0.0f, 0.0f ) );
		if ( Backing?.IsValid == true ) Backing.SetEdited( true );
		RememberInt( SetKey( param, false ) ?? param, value );
		return true;
	}

	/// <summary>
	/// Overrides/Sets an bool within the material
	/// </summary>
	public bool Set( string param, bool value ) => Set( param, new Vector4( value ? 1.0f : 0.0f, 0.0f, 0.0f, 0.0f ) );
}
