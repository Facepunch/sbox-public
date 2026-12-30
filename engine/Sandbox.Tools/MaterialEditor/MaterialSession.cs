using Borealis.Slang;
using System;
using System.Globalization;
using System.IO;

namespace Editor;

/// <summary>
/// A material asset open for editing: its <see cref="MaterialDocument"/>, the loaded <see cref="Sandbox.Material"/> every
/// scene draws, and what its shader offers (<see cref="Schema"/>). One per asset, shared by every sheet showing it, so
/// they all show the same edits and undo history. Edits reach every draw of the material as they're made, without a save:
/// a value is set on the loaded file's material itself (<see cref="Material.SetOnFile(string, Vector4)"/>), and anything
/// else (a feature, a texture, the shader, attributes) has the material compiled in memory a moment after the last edit.
/// Saving writes the file and compiles it.
/// </summary>
public sealed partial class MaterialSession
{
	static readonly Dictionary<Asset, MaterialSession> sessions = new();

	/// <summary>How long after the last edit needing one the material is compiled in memory.</summary>
	const float CompileDelay = 0.25f;

	/// <summary>The material's asset.</summary>
	public Asset Asset { get; }

	/// <summary>Its <c>.vmat</c>, as edited.</summary>
	public MaterialDocument Document { get; private set; }

	/// <summary>The loaded material: what every scene, the game included, draws it with. Null when it couldn't load.</summary>
	public Material Material { get; }

	/// <summary>What the shader offers in the material's feature state; null when it can't be read (<see cref="SchemaError"/>).</summary>
	public MaterialSchema Schema { get; private set; }

	/// <summary>Why there's no <see cref="Schema"/>; null when there is one.</summary>
	public string SchemaError { get; private set; }

	/// <summary>
	/// The shader the material compiles for (<c>shaders/standard.shader</c>), however the file names it (<c>standard.vfx</c>);
	/// null when it can't be found.
	/// </summary>
	internal string ResolvedShader { get; private set; }

	/// <summary>Moves on with every change to the document or the schema.</summary>
	public int Version { get; private set; }

	/// <summary>Called after every change to the document or the schema.</summary>
	public event Action Changed;

	/// <summary>The last in-memory compile failed: the material draws as it last compiled.</summary>
	public bool CompileFailed { get; private set; }

	int users;
	Dictionary<string, string> applied;
	string appliedBlocks;
	RealTimeSince sinceStructuralEdit;
	bool compilePending;
	bool replaced;

	// In the in-memory compile: the material compiler hands what it makes to the renderer (CompiledInMemory)
	bool replacing;
	readonly Dictionary<string, Vector4> vectors = new( StringComparer.OrdinalIgnoreCase );
	readonly Borealis.Backend.BackendDevice device;
	RealTimeSince sinceDiskCheck;

	MaterialSession( Asset asset )
	{
		Asset = asset;
		Material = Material.Load( asset.RelativePath );
		Document = MaterialDocument.Load( asset.AbsolutePath );
		Document.Changed += OnDocumentChanged;
		applied = Snapshot( Document );
		appliedBlocks = BlocksOf( Document );
		ReadSchema();
		device = Borealis.RenderHost.Current?.Device as Borealis.Backend.BackendDevice;
		if ( device is not null ) device.MaterialReloaded += OnMaterialReloaded;
	}

	/// <summary>
	/// The session for <paramref name="asset"/>, opened if it isn't: each call needs a <see cref="Release"/>. Null for an
	/// asset that isn't an editable material (a cloud one, or one without its source).
	/// </summary>
	public static MaterialSession Open( Asset asset )
	{
		if ( asset is null || asset.AssetType != AssetType.Material || !asset.HasSourceFile || asset.IsProcedural ) return null;
		if ( AssetSystem.IsCloudInstalled( asset.Package ) || !File.Exists( asset.AbsolutePath ) ) return null;

		if ( !sessions.TryGetValue( asset, out var session ) )
		{
			session = new MaterialSession( asset );
			sessions[asset] = session;
		}

		session.users++;
		return session;
	}

	/// <summary>
	/// The session for <paramref name="asset"/> when one is open, without opening one or counting as a user.
	/// </summary>
	public static MaterialSession Find( Asset asset ) => asset is not null && sessions.TryGetValue( asset, out var session ) ? session : null;

	/// <summary>
	/// A sheet stopped showing it. With none left it closes, unless it has unsaved edits: those stay, live on the
	/// material, until it's opened again and saved or put back.
	/// </summary>
	public void Release()
	{
		if ( --users > 0 ) return;
		users = 0;
		EndLive();
		if ( compilePending ) CompileNow();
		if ( settingsPending ) CompileSettingsNow();
		if ( Document.IsDirty ) return;
		Close();
	}

	void Close()
	{
		compileErrors.TryRemove( CompileErrorKey, out _ );
		if ( replaced ) DropReplacement();
		Document.Changed -= OnDocumentChanged;
		sessions.Remove( Asset );
		if ( device is not null ) device.MaterialReloaded -= OnMaterialReloaded;

		// The file has the features now (saved, or put back): the material draws them from it again, so an edit to the file
		// made elsewhere isn't hidden under the editor's
		if ( setFeatures ) Material?.SetFeaturesOnFile( null );
		setFeatures = false;
	}

	// Whether features were set on the loaded material, to be taken off when it closes
	bool setFeatures;

	/// <summary>Whether it has edits not yet saved.</summary>
	public bool IsDirty => livePending || Document.IsDirty;

	/// <summary>Whether it's a material this session can show: its file read, its shader found.</summary>
	public bool HasSchema => Schema is not null;

	/// <summary>The value of a property as four floats: what the material sets, else the shader's default.</summary>
	public Vector4 GetVector( MaterialSchema.Property property )
	{
		if ( vectors.TryGetValue( property.Name, out var value ) ) return value;
		var d = property.Default;
		return d is { Length: 4 } ? new Vector4( d[0], d[1], d[2], d[3] ) : default;
	}

	/// <summary>
	/// Set a property's value: written as the material editor writes it (a number, or <c>[x y z w]</c>), and set on the
	/// material straight away. Edits of the same <paramref name="group"/> (one drag) are one undo step.
	/// </summary>
	public void SetVector( MaterialSchema.Property property, Vector4 value, string group = null )
	{
		// The same drag again: the device and the sheet take the value now, the document once the drag ends (EndUndoGroup), so
		// a drag allocates nothing a frame after its first
		if ( group is not null && ReferenceEquals( liveProperty, property ) && liveGroup == group )
		{
			if ( liveValue == value ) return;
			liveValue = value;
			livePending = true;
			Asset.HasUnsavedChanges = true;
			vectors[property.Name] = value;
			if ( !SetOnMaterial( property, value ) ) WriteLive();
			return;
		}

		EndLive();
		WriteText( property, value, group );
		if ( group is not null ) (liveProperty, liveGroup, liveValue) = (property, group, value);
	}

	/// <summary>A value written into the document, as an undo step merged with the rest of its <paramref name="group"/>.</summary>
	void WriteText( MaterialSchema.Property property, Vector4 value, string group )
	{
		var text = property.Components == 1 && property.Kind != MaterialSchema.PropertyKind.Texture
			? (property.Kind == MaterialSchema.PropertyKind.Float ? MaterialDocument.FormatFloat( value.x ) : ((int)MathF.Round( value.x )).ToString( CultureInfo.InvariantCulture ))
			: VectorText( value, property.Components );
		Document.Set( property.Name, text, group: group, name: $"Change {MaterialSchema.DisplayName( property.Name )}" );
	}

	static string VectorText( Vector4 v, int components )
	{
		// Four components, as the material editor writes every vector
		_ = components;
		return $"[{v.x.ToString( "F6", CultureInfo.InvariantCulture )} {v.y.ToString( "F6", CultureInfo.InvariantCulture )} {v.z.ToString( "F6", CultureInfo.InvariantCulture )} {v.w.ToString( "F6", CultureInfo.InvariantCulture )}]";
	}

	/// <summary>The file an input texture reads (<c>materials/rock_color.png</c>), or null when the material names none.</summary>
	public string GetTexture( MaterialSchema.Property property ) => Document.Get( property.Name );

	/// <summary>Set the file an input texture reads; null takes it out, so the shader's default is used.</summary>
	public void SetTexture( MaterialSchema.Property property, string file )
	{
		EndLive();
		Document.Set( property.Name, string.IsNullOrWhiteSpace( file ) ? null : file.Replace( '\\', '/' ), name: $"Change {MaterialSchema.DisplayName( property.Name )}" );
	}

	/// <summary>A feature's value: what the material sets, else the feature's lowest.</summary>
	public int GetFeature( MaterialSchema.Feature feature ) => Document.Get( feature.Name ) is null ? feature.Min : Document.GetFeature( feature.Name );

	/// <summary>Set a feature's value, as one undo step.</summary>
	public void SetFeature( MaterialSchema.Feature feature, int value )
	{
		EndLive();
		Document.SetFeature( feature.Name, Math.Clamp( value, feature.Min, feature.Max ) );
	}

	/// <summary>What the features are now, for <see cref="MaterialSchema.RuledOut"/>.</summary>
	public IReadOnlyDictionary<string, int> Features => Document.Features;

	public bool CanUndo => Document.CanUndo;
	public bool CanRedo => Document.CanRedo;
	public void Undo() { EndLive(); Document.Undo(); }
	public void Redo() { EndLive(); Document.Redo(); }

	/// <summary>The drag is over: the next edit is an undo step of its own.</summary>
	public void EndUndoGroup()
	{
		EndLive();
		Document.EndUndoGroup();
	}

	// A drag in progress: its property and undo group, and its latest value, not yet in the document while livePending
	MaterialSchema.Property liveProperty;
	string liveGroup;
	Vector4 liveValue;
	bool livePending;

	/// <summary>The drag's latest value into the document, if it isn't there yet.</summary>
	void WriteLive()
	{
		if ( !livePending ) return;
		livePending = false;
		WriteText( liveProperty, liveValue, liveGroup );
	}

	/// <summary>The drag ends: its value in the document, and the next edit a new one.</summary>
	void EndLive()
	{
		WriteLive();
		liveProperty = null;
		liveGroup = null;
	}

	/// <summary>Write the file and compile it: the asset no longer has unsaved changes.</summary>
	public void Save()
	{
		TrySave();
	}

	/// <summary>Save without losing edits on an I/O error or an external change. The sheet displays <see cref="Error"/>.</summary>
	public bool TrySave()
	{
		EndLive();
		try
		{
			Document.Save( Asset.AbsolutePath );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			SetError( e.Message );
			return false;
		}

		Error = null;
		HasExternalChanges = false;
		compilePending = false;
		Asset.HasUnsavedChanges = false;
		if ( replaced ) DropReplacement();
		if ( settingsPending ) CompileSettingsNow();
		CompileSaved( false );
		if ( setFeatures ) Material?.SetFeaturesOnFile( null );
		setFeatures = false;

		Version++;
		Changed?.Invoke();
		if ( users == 0 ) Close();
		return true;
	}

	/// <summary>The in-memory compile goes: the file as saved draws again.</summary>
	void DropReplacement()
	{
		replaced = false;
		Material.ClearReplacedFile( Asset.Path );
		Asset.ClearInMemoryReplacement();
	}

	/// <summary>
	/// The material compiler compiled <paramref name="relativePath"/> from memory: when that's a session's in-memory compile,
	/// the renderer draws <paramref name="data"/> for it rather than the file on disk.
	/// </summary>
	internal static void CompiledInMemory( string relativePath, byte[] data )
	{
		foreach ( var session in sessions.Values )
		{
			if ( !session.replacing || !string.Equals( session.Asset.RelativePath?.Replace( '\\', '/' ), relativePath, StringComparison.OrdinalIgnoreCase ) ) continue;
			Material.ReplaceFile( session.Asset.Path, data );
			return;
		}
	}

	/// <summary>
	/// Write it as a new material at <paramref name="absolutePath"/> and return that file's asset. The edits go with it: this
	/// material goes back to how it was saved.
	/// </summary>
	public Asset SaveAs( string absolutePath )
	{
		EndLive();
		if ( string.Equals( Path.GetFullPath( absolutePath ), Path.GetFullPath( Asset.AbsolutePath ), StringComparison.OrdinalIgnoreCase ) ) return TrySave() ? Asset : null;
		if ( Find( AssetSystem.FindByPath( absolutePath ) ) is { IsDirty: true } )
		{
			SetError( "That material has unsaved edits. Save or revert it before replacing it." );
			return null;
		}
		// The Save As file dialog confirms replacement of an existing destination.
		try { File.WriteAllBytes( absolutePath, Document.ToBytes() ); }
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { SetError( e.Message ); return null; }
		var asset = AssetSystem.RegisterFile( absolutePath );
		if ( asset is null ) { SetError( "The copy was written, but it is outside the project's asset folders." ); return null; }
		asset?.Compile( false );
		if ( Document.IsDirty ) Discard();
		return asset;
	}

	/// <summary>Choose a new material file for the edits and inspect the saved copy.</summary>
	public void SaveAs()
	{
		var path = EditorUtility.SaveFileDialog( "Save Material As", "vmat", Path.Combine( Path.GetDirectoryName( Asset.AbsolutePath ), Path.GetFileNameWithoutExtension( Asset.AbsolutePath ) + "_copy.vmat" ) );
		if ( !string.IsNullOrEmpty( path ) && SaveAs( path ) is { } asset ) EditorUtility.InspectorObject = asset;
	}

	/// <summary>How many of the shader's values (not textures) the material sets, rather than leaving at the shader's default.</summary>
	public int ValuesSet
	{
		get
		{
			if ( Schema is null ) return 0;
			var count = 0;
			foreach ( var property in Schema.Properties )
			{
				if ( property.Kind != MaterialSchema.PropertyKind.Texture && applied.ContainsKey( property.Name ) ) count++;
			}

			return count;
		}
	}

	/// <summary>How many values (not textures) the shader offers.</summary>
	public int ValueCount
	{
		get
		{
			if ( Schema is null ) return 0;
			var count = 0;
			foreach ( var property in Schema.Properties )
			{
				if ( property.Kind != MaterialSchema.PropertyKind.Texture ) count++;
			}

			return count;
		}
	}

	/// <summary>
	/// The textures the material's compile made or names (its generated textures, and any it reads as they are): what it
	/// costs in texture memory. As last compiled to disk, so an edit shows here once saved.
	/// </summary>
	public IReadOnlyList<Texture> Textures
	{
		get
		{
			var textures = new List<Texture>();
			foreach ( var reference in Asset.GetReferences( false ) )
			{
				if ( reference.AssetType != AssetType.Texture ) continue;
				if ( Texture.Load( reference.Path ) is { IsValid: true } texture && !textures.Contains( texture ) ) textures.Add( texture );
			}

			return textures;
		}
	}

	/// <summary>Compile the saved file again, in full: MET's Force Compile.</summary>
	public void ForceCompile()
	{
		if ( !TrySave() ) return;
		CompileSaved( true );
		Version++;
	}

	void CompileSaved( bool full )
	{
		compileErrors[CompileErrorKey] = "";
		try
		{
			CompileFailed = !Asset.Compile( full );
			var diagnostic = compileErrors.GetValueOrDefault( CompileErrorKey );
			Error = CompileFailed ? (string.IsNullOrEmpty( diagnostic ) ? SchemaError ?? "Material compilation failed. Check the editor console for details." : diagnostic) : null;
		}
		finally { compileErrors.TryRemove( CompileErrorKey, out _ ); }
	}

	/// <summary>
	/// New materials from <paramref name="images"/>, each next to its images and named for them: one per set of images that
	/// share a name before a suffix <paramref name="shader"/> reads (<c>rock_color.png</c>, <c>rock_normal.png</c>). A material
	/// already there is returned as it is. None when no image has a suffix the shader reads.
	/// </summary>
	public static IReadOnlyList<Asset> CreateFromImages( IEnumerable<Asset> images, string shader = null )
	{
		shader ??= MaterialGenerator.DefaultShader;
		if ( MaterialGenerator.GetSuffixMap( shader ) is not { } suffixes ) return [];

		var made = new List<Asset>();
		foreach ( var set in MaterialGenerator.SetsOf( images, suffixes.Keys ) )
		{
			if ( MaterialGenerator.GetOrCreateMaterial( set, shader, suffixes ) is { } path && AssetSystem.FindByPath( path ) is { } asset ) made.Add( asset );
		}

		return made;
	}

	/// <summary>
	/// Throw the unsaved edits away: the file as it was saved comes back, on the material too, and the undo history
	/// with it. The asset inspector's "Don't Save".
	/// </summary>
	public void Discard()
	{
		// The drag's value in the document first, so taking the document back sets the saved value on the material
		EndLive();
		compilePending = false;
		MaterialDocument saved;
		try { saved = MaterialDocument.Load( Asset.AbsolutePath ); }
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { SetError( e.Message ); return; }
		Document.Changed -= OnDocumentChanged;
		var before = applied;
		Document = saved;
		Document.Changed += OnDocumentChanged;
		Asset.HasUnsavedChanges = false;

		// Values go back on the material as any edit does; the rest by dropping the in-memory compile
		Apply( before, Snapshot( Document ), BlocksOf( Document ) );
		compilePending = false;
		if ( replaced ) DropReplacement();
		if ( setFeatures ) Material?.SetFeaturesOnFile( null );
		setFeatures = false;
		Error = null;
		HasExternalChanges = false;
		CompileFailed = false;

		if ( users <= 0 ) Close();
		Version++;
		Changed?.Invoke();
	}

	/// <summary>The edits since the last save undone, as one step that can be undone in turn.</summary>
	public void Revert()
	{
		EndLive();
		try
		{
			Document.Reload( undoable: true );
			HasExternalChanges = false;
			Error = null;
			Version++;
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { SetError( e.Message ); }
	}

	void OnDocumentChanged()
	{
		Asset.HasUnsavedChanges = Document.IsDirty;
		Apply( applied, Snapshot( Document ), BlocksOf( Document ) );
		Version++;
		Changed?.Invoke();
	}

	/// <summary>
	/// Take the material from the values in <paramref name="before"/> to those in <paramref name="now"/>: each property's value
	/// set on it, each feature set, the schema read again when the shader or a feature changed, and an in-memory compile
	/// queued for what can't be set (a texture, the shader, attributes).
	/// </summary>
	void Apply( Dictionary<string, string> before, Dictionary<string, string> now, string blocks )
	{
		var schemaChanged = false;
		var featuresChanged = false;
		var structural = blocks != appliedBlocks;

		foreach ( var key in before.Keys.Union( now.Keys, StringComparer.OrdinalIgnoreCase ) )
		{
			before.TryGetValue( key, out var was );
			now.TryGetValue( key, out var value );
			if ( was == value ) continue;

			if ( key.Equals( "shader", StringComparison.OrdinalIgnoreCase ) )
			{
				schemaChanged = true;
				structural = true;
				continue;
			}

			// A feature goes to the device as a value does, unless it changes the inputs (a texture it adds): see below
			if ( key.StartsWith( "F_", StringComparison.Ordinal ) )
			{
				featuresChanged = true;
				continue;
			}

			var property = Schema?.Find( key );
			if ( property is null || property.Kind == MaterialSchema.PropertyKind.Texture )
			{
				structural = true;
				continue;
			}

			// Not loaded on the device: whatever loads it later reads the in-memory compile
			if ( !SetOnMaterial( property, value ) ) structural = true;
		}

		applied = now;
		appliedBlocks = blocks;
		if ( schemaChanged || featuresChanged ) ReadSchema();
		CacheValues();

		// Update overrides even when a revert also changes textures. The delayed compile builds any newly enabled inputs.
		if ( featuresChanged || schemaChanged )
		{
			ApplyFeatures();
			structural = true;
		}

		if ( structural )
		{
			compilePending = true;
			sinceStructuralEdit = 0;
		}
	}

	/// <summary>
	/// A property's value set on the material's loaded file: its text, or the shader's default where the material doesn't
	/// set it. False when the file isn't loaded (or the value can't be read), so nothing drew the edit.
	/// </summary>
	bool SetOnMaterial( MaterialSchema.Property property, string text )
	{
		if ( Material is null ) return false;
		var v = text is null ? property.Default : VmatSource.Vector( text );
		if ( v is not { Length: 4 } ) return false;

		return SetOnMaterial( property, new Vector4( v[0], v[1], v[2], v[3] ) );
	}

	bool SetOnMaterial( MaterialSchema.Property property, Vector4 value )
	{
		if ( Material is null ) return false;
		if ( property.Kind == MaterialSchema.PropertyKind.Int && property.Components == 1 ) return Material.SetOnFile( property.Name, (int)MathF.Round( value.x ) );
		return Material.SetOnFile( property.Name, value );
	}

	/// <summary>Each property's value, read once per change rather than by every control every frame.</summary>
	void CacheValues()
	{
		vectors.Clear();
		if ( Schema is null ) return;
		foreach ( var property in Schema.Properties )
		{
			if ( property.Kind == MaterialSchema.PropertyKind.Texture ) continue;
			if ( !applied.TryGetValue( property.Name, out var text ) ) continue;
			var v = VmatSource.Vector( text );
			vectors[property.Name] = new Vector4( v[0], v[1], v[2], v[3] );
		}
	}

	void ReadSchema()
	{
		var shader = Document.Shader;
		ResolvedShader = null;
		try
		{
			if ( SlangMaterialCompiler.ModuleOf( shader ?? "", Asset.AbsolutePath, Asset.RelativePath ) is not var (module, resolved) )
			{
				Schema = null;
				SchemaError = string.IsNullOrWhiteSpace( shader ) ? "The material names no shader" : $"Can't find the shader \"{shader}\"";
			}
			else
			{
				ResolvedShader = resolved;
				Schema = MaterialSchema.Read( module, Document.Features );
				SchemaError = null;
			}
		}
		catch ( Exception e ) when ( e is IOException or InvalidOperationException or ArgumentException or FormatException )
		{
			Schema = null;
			SchemaError = $"Can't read the shader \"{shader}\": {e.Message}";
		}

		CacheValues();
	}

	/// <summary>The in-memory compile, once edits needing one have stopped for a moment.</summary>
	[EditorEvent.Frame]
	static void Frame()
	{
		if ( sessions.Count == 0 ) return;
		foreach ( var session in sessions.Values.ToArray() )
		{
			if ( session.compilePending && session.sinceStructuralEdit > CompileDelay ) session.CompileNow();
			if ( session.settingsPending && session.sinceSettingsEdit > CompileDelay ) session.CompileSettingsNow();
			if ( session.sinceDiskCheck > 1 ) session.CheckSource();
		}
	}

	void CompileNow()
	{
		EndLive();
		compilePending = false;
		replacing = true;
		try
		{
			compileErrors[CompileErrorKey] = "";
			CompileFailed = !Asset.SetInMemoryReplacement( Document.Text );
			var diagnostic = compileErrors.GetValueOrDefault( CompileErrorKey );
			Error = CompileFailed ? (string.IsNullOrEmpty( diagnostic ) ? SchemaError ?? "Material compilation failed. Check the editor console for details." : diagnostic) : null;
		}
		catch ( Exception e )
		{
			CompileFailed = true;
			Error = e.Message;
		}
		finally
		{
			compileErrors.TryRemove( CompileErrorKey, out _ );
			replacing = false;
		}

		replaced = true;
		texturesMade++;
		Version++;
		Changed?.Invoke();
	}

	/// <summary>Unsaved materials, including sheets no longer visible in the inspector.</summary>
	public static IReadOnlyList<MaterialSession> Unsaved => sessions.Values.Where( x => x.IsDirty ).ToList();

	/// <summary>Save every open material, including hidden inline edits.</summary>
	public static bool SaveAll()
	{
		var saved = true;
		foreach ( var session in Unsaved ) saved &= session.TrySave();
		return saved;
	}

	/// <summary>A save, reload or compile error displayed in the inspector.</summary>
	public string Error { get; private set; }

	/// <summary>The file changed outside this session while there are local edits.</summary>
	public bool HasExternalChanges { get; private set; }

	static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> compileErrors = new( StringComparer.OrdinalIgnoreCase );
	string CompileErrorKey => Asset.AbsolutePath.Replace( '\\', '/' );
	internal static void ReportCompileError( string path, string error )
	{
		path = path.Replace( '\\', '/' );
		if ( compileErrors.TryGetValue( path, out var previous ) ) compileErrors.TryUpdate( path, error, previous );
	}

	void SetError( string message )
	{
		Error = message;
		Version++;
		Changed?.Invoke();
	}

	internal void CheckSource()
	{
		sinceDiskCheck = 0;
		try
		{
			var changed = Document.HasExternalChanges;
			if ( changed && !IsDirty ) Document.Reload();
			var conflict = changed && IsDirty;
			if ( conflict != HasExternalChanges ) { HasExternalChanges = conflict; Version++; }
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { SetError( e.Message ); }
	}

	void ApplyFeatures()
	{
		if ( Material is null || Schema is null ) return;
		// Omitted features mean the shader's default, never an older in-memory compile's value.
		var features = Schema.Features.ToDictionary( x => x.Name, GetFeature, StringComparer.OrdinalIgnoreCase );
		foreach ( var (name, value) in Document.Features ) features[name] = value;
		setFeatures = Material.SetFeaturesOnFile( features );
	}

	void OnMaterialReloaded( string path )
	{
		if ( !string.Equals( path.Replace( '\\', '/' ), Asset.Path.Replace( '\\', '/' ), StringComparison.OrdinalIgnoreCase ) ) return;
		// File reloads (including shared image recompiles) must not erase unsaved slider edits.
		if ( IsDirty && Schema is not null )
		{
			foreach ( var property in Schema.Properties )
				if ( property.Kind != MaterialSchema.PropertyKind.Texture ) SetOnMaterial( property, GetVector( property ) );
			ApplyFeatures();
		}
		texturesMade++;
		Version++;
	}

	/// <summary>The material's values (not its blocks) by key.</summary>
	static Dictionary<string, string> Snapshot( MaterialDocument document )
	{
		var values = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (key, value) in VmatText.Parse( document.Text ).Values ) values.TryAdd( key, value );
		return values;
	}

	/// <summary>The material's blocks (<c>Attributes</c>, <c>SystemAttributes</c>) as text, to tell when one changed.</summary>
	static string BlocksOf( MaterialDocument document )
	{
		var text = VmatText.Parse( document.Text );
		var blocks = new System.Text.StringBuilder();
		foreach ( var entry in text.Material.Entries )
		{
			if ( entry.Block is null ) continue;
			blocks.Append( entry.Key ).Append( '{' );
			foreach ( var inner in entry.Block.Entries ) blocks.Append( inner.Key ).Append( '=' ).Append( inner.Value ).Append( ';' );
			blocks.Append( '}' );
		}

		return blocks.ToString();
	}
}
