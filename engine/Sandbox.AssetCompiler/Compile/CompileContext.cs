using System.Globalization;
using System.Text;
using System.Text.Json;
using Borealis.Source2.Resources;
using Sandbox.AssetCompiler.Resources;

namespace Sandbox.AssetCompiler;

/// <summary>
/// One resource being compiled: what it's made from, and what goes into its file. Everything read through it is recorded
/// as a dependency. Reading and reporting are safe from several threads; writing the resource isn't.
/// </summary>
public sealed class CompileContext
{
	internal const string InputArgument = "___OverrideInputData___";

	readonly Lock sync = new();
	readonly CompileContext parent;
	readonly byte[] input;
	readonly uint inputFingerprint;
	readonly SortedDictionary<string, (string Path, EditInput Input)> inputs = new( StringComparer.Ordinal );
	readonly SortedDictionary<string, (string Path, EditInput Input)> moreInputs = new( StringComparer.Ordinal );
	readonly Dictionary<string, (object Value, uint Fingerprint)> given = new( StringComparer.OrdinalIgnoreCase );
	readonly List<string> references = [];
	readonly CompiledResource resource = new();
	readonly List<(string Name, byte[] Data, int Alignment)> blocks = [];
	readonly EditInfo info = new();
	bool failed;

	internal CompileContext( CompileSession session, CompileContext parent, TypeCompiler compiler, ContentFile source, byte[] input, uint inputFingerprint, bool isChild )
	{
		Session = session;
		this.parent = parent;
		this.input = input;
		this.inputFingerprint = inputFingerprint;
		IsChild = isChild;
		Compiler = compiler;
		Source = source;
		ResourceName = ResourceNames.Fix( Path.ChangeExtension( source.Mod is null ? Path.GetFileName( source.RelativePath ) : source.RelativePath, compiler.Extension ) );
	}

	public CompileSession Session { get; }

	public TypeCompiler Compiler { get; }

	/// <summary>The file being compiled.</summary>
	public ContentFile Source { get; }

	/// <summary>
	/// The mount a file that's missing would be in: the one of the asset someone made, as a child can be generated into another.
	/// </summary>
	string HomeMod => parent?.HomeMod ?? Source.Mod;

	/// <summary>What the resource is called, without _c.</summary>
	public string ResourceName { get; }

	/// <summary>Made by another asset's compile, and never compiled without it.</summary>
	public bool IsChild { get; }

	/// <summary>What it's compiled from isn't the source's file but what a parent, or an editor with unsaved changes, gave it.</summary>
	public bool HasInput => input is not null;

	/// <summary>Only <see cref="ReadCompiled"/> and <see cref="AddCompiledRead"/> matter, and nothing is written.</summary>
	public bool Describing => Session.Options.Describing;

	public CancellationToken Token => Session.Options.Token;

	public bool Failed => failed;

	// What it's made from

	/// <summary>The source's bytes. A child's are what its parent gave it.</summary>
	public byte[] ReadSource()
	{
		if ( input is not null )
		{
			AddArgument( InputArgument, "BinaryBlobArg", inputFingerprint, 0 );
			return input;
		}
		return ReadInput( Source.FullPath );
	}

	/// <summary>The source as text, without a byte order mark. Binary KV3 is turned into the text that says the same.</summary>
	public string ReadSourceText() => Text( ReadSource() );

	/// <summary>
	/// Finds a file by its path in the mounts, its full path, or its path from the source's folder when it starts with a dot.
	/// Returns null if it isn't there, and records nothing.
	/// </summary>
	public ContentFile Resolve( string path )
	{
		if ( string.IsNullOrWhiteSpace( path ) ) return null;
		return Session.Options.Mounts.Find( Local( path ) );
	}

	string Local( string path ) => path.StartsWith( "./" ) || path.StartsWith( "../" ) || path.StartsWith( ".\\" ) || path.StartsWith( "..\\" )
		? Path.GetFullPath( Path.Combine( Path.GetDirectoryName( Source.FullPath ), path ) ) : path;

	/// <summary>
	/// Reads a source file this compile depends on. When it's missing the compile fails, unless it's
	/// <paramref name="optional"/>: then this is null, and the asset compiles again if the file appears.
	/// </summary>
	public byte[] ReadInput( string path, bool optional = false )
	{
		var file = Session.Options.Mounts.Locate( Local( path ), HomeMod );
		if ( !Session.FileExists( file ) )
		{
			if ( !optional ) throw new CompileException( $"Can't find {path}" );
			Record( file, 0, InputFlags.Optional );
			return null;
		}

		var data = ReadAll( file.FullPath );
		Record( file, CompileSession.Checksum( data ), InputFlags.Exists | (optional ? InputFlags.Optional : 0) );
		return data;
	}

	/// <inheritdoc cref="ReadSourceText"/>
	public string ReadInputText( string path, bool optional = false ) => ReadInput( path, optional ) is { } data ? Text( data ) : null;

	/// <summary>Records a source file as a dependency without needing its bytes. False if it isn't there.</summary>
	public bool AddInput( string path, bool optional = false ) => ReadInput( path, optional ) is not null;

	static string Text( byte[] data )
	{
		if ( Kv3BinaryReader.IsBinary( data ) ) return Kv3TextSerializer.Write( Kv3BinaryReader.Read( data ) );
		using var reader = new StreamReader( new MemoryStream( data ), Encoding.UTF8 );
		return reader.ReadToEnd();
	}

	/// <summary>Editors replace files by renaming over them, which locks or removes one for a moment.</summary>
	byte[] ReadAll( string path )
	{
		for ( var attempt = 0; ; attempt++ )
		{
			try
			{
				return Session.ReadFile( path );
			}
			catch ( IOException ) when ( attempt < 10 )
			{
				Thread.Sleep( 10 );
			}
		}
	}

	void Record( ContentFile file, uint checksum, InputFlags flags )
	{
		var entry = new EditInput( file.RelativePath, ModName( file.Mod ), checksum, flags );
		lock ( sync )
		{
			// A child keeps its own source out of its inputs: only its parent can compile it again
			var list = IsChild ? moreInputs : inputs;
			var key = file.FullPath.ToLowerInvariant();

			// Read as an input that has to be there and as an optional one, it has to be there
			if ( list.TryGetValue( key, out var known ) ) entry = entry with { Flags = entry.Flags & (known.Input.Flags | ~InputFlags.Optional) };
			list[key] = (file.FullPath, entry);
		}
		parent?.Record( file, checksum, flags );
	}

	static string ModName( string mod ) => mod is null ? "" : mod.EndsWith( "_src", StringComparison.OrdinalIgnoreCase ) ? mod[..^4] : mod;

	/// <summary>
	/// Another asset's compiled file, by the asset's path ("models/dev/box.vmdl"). Null when it has none, which is an error for
	/// the caller to report, or while <see cref="Describing"/> when it isn't built yet.
	/// </summary>
	public ResourceFile ReadCompiled( string path, bool orderOnly = false )
	{
		var made = Session.FindOutput( ResourceNames.Fix( path ) + "_c" );
		if ( made is not null ) return ResourceFile.Read( made.Data );

		var read = AddCompiledRead( path, orderOnly );
		return read.Compiled is null ? null : ResourceFile.Read( ReadAll( read.Compiled ) );
	}

	/// <summary>
	/// Says this compile reads another asset's compiled file, so that one is built first and a change to it compiles this
	/// one again (unless <paramref name="orderOnly"/>).
	/// </summary>
	public CompiledRead AddCompiledRead( string path, bool orderOnly = false )
	{
		var source = Session.Options.Mounts.Locate( Local( path ), HomeMod );
		return AddCompiledRead( source, Session.Options.Mounts.Find( source.RelativePath + "_c" ), orderOnly );
	}

	CompiledRead AddCompiledRead( ContentFile source, ContentFile compiled, bool orderOnly )
	{
		var read = new CompiledRead( source.FullPath, compiled?.FullPath, orderOnly );
		Session.Add( read );

		if ( !Describing && !orderOnly && !IsOwnOutput( source ) )
		{
			if ( compiled is null ) Record( source with { FullPath = source.FullPath + "_c", RelativePath = source.RelativePath + "_c" }, 0, InputFlags.Optional | InputFlags.Game );
			else Record( compiled, CompileSession.Checksum( ReadAll( compiled.FullPath ) ), InputFlags.Exists | InputFlags.Game );
		}
		return read;
	}

	/// <summary>The compiled file of this source, or of one it's compiled for.</summary>
	bool IsOwnOutput( ContentFile source )
	{
		for ( var context = this; context is not null; context = context.parent )
		{
			if ( string.Equals( context.Source.FullPath, source.FullPath, StringComparison.OrdinalIgnoreCase ) ) return true;
		}
		return false;
	}

	/// <summary>
	/// Reports that a special dependency of <paramref name="compiler"/>'s stands for reading a file, which isn't an input then:
	/// only what <paramref name="fingerprint"/> is worked out from matters. Only the build's record of the compile has it, as
	/// the name can have paths of this computer's in it. A compile outside a build depends on the file itself.
	/// </summary>
	public void AddCovered( string path, string compiler, string name, uint fingerprint, uint data = 0 ) =>
		Session.Add( new CoveredRead( Session.Options.Mounts.Locate( Local( path ), HomeMod ).FullPath, new EditSpecial( name, compiler, fingerprint, data ) ) );

	/// <summary>
	/// Something besides files the output depends on: a name and number <see cref="TypeCompiler.Fingerprint"/> can work out
	/// <paramref name="fingerprint"/> from again later.
	/// </summary>
	public void AddSpecial( string name, uint fingerprint, uint data = 0 )
	{
		AddSpecial( new EditSpecial( name, Compiler.Identifier, fingerprint, data ) );
		for ( var ancestor = parent; ancestor is not null; ancestor = ancestor.parent )
			ancestor.AddSpecial( new EditSpecial( name, Compiler.Identifier, fingerprint, data ) );
	}

	void AddSpecial( EditSpecial special )
	{
		lock ( sync )
		{
			if ( !info.Special.Contains( special ) ) info.Special.Add( special );
		}
	}

	/// <summary>A setting given to the compile, or by the parent to a child.</summary>
	public T Argument<T>( string name, T fallback = default )
	{
		for ( var context = this; context is not null; context = context.parent )
		{
			if ( !context.given.TryGetValue( name, out var found ) ) continue;
			context.AddArgument( name, typeof( T ).Name, found.Fingerprint, 0 );
			return (T)found.Value;
		}

		var value = Session.Options.Arguments.TryGetValue( name, out var text ) ? (T)Parse( text, typeof( T ) ) : fallback;
		for ( var context = this; context is not null; context = context.parent )
			context.AddArgument( name, typeof( T ).Name, ArgumentFingerprint( value ), ArgumentFingerprint( fallback ) );
		return value;
	}

	static object Parse( string text, Type type )
	{
		type = Nullable.GetUnderlyingType( type ) ?? type;
		if ( type == typeof( bool ) ) return text is not ("" or "0") && !text.Equals( "false", StringComparison.OrdinalIgnoreCase );
		return Convert.ChangeType( text, type, CultureInfo.InvariantCulture );
	}

	/// <summary>What an argument an older compile used comes to with today's settings.</summary>
	internal static uint CurrentFingerprint( CompileOptions options, EditArgument argument, uint inputFingerprint )
	{
		if ( argument.Name == InputArgument ) return inputFingerprint;
		if ( !options.Arguments.TryGetValue( argument.Name, out var text ) ) return argument.Default;
		return ArgumentFingerprint( Parse( text, argument.Type switch
		{
			"Boolean" => typeof( bool ),
			"Int32" => typeof( int ),
			"Single" => typeof( float ),
			_ => typeof( string ),
		} ) );
	}

	static uint ArgumentFingerprint( object value ) => value switch
	{
		null => 0,
		bool flag => flag ? 1u : 0,
		int number => (uint)number,
		float number => BitConverter.SingleToUInt32Bits( number ),
		_ => CompileSession.Checksum( Encoding.UTF8.GetBytes( Convert.ToString( value, CultureInfo.InvariantCulture ) ) ),
	};

	void AddArgument( string name, string type, uint fingerprint, uint fallback )
	{
		var argument = new EditArgument( name, type, fingerprint, fallback );
		lock ( sync )
		{
			if ( !info.Arguments.Contains( argument ) ) info.Arguments.Add( argument );
		}
	}

	// What it makes

	/// <summary>The resource's own data: its DATA block, unless its type keeps none.</summary>
	public ResourceStream Data { get; } = new();

	/// <summary>Data after the resource's blocks, which the engine reads apart from it.</summary>
	public MemoryStream Streaming { get; } = new();

	/// <summary>Which layout of the type's data this is.</summary>
	public int ResourceVersion { get => resource.Version; set => resource.Version = checked((ushort)value); }

	/// <summary>Written ahead of the resource's own blocks, so what <see cref="WriteBlock(string, byte[], int)"/> returns can be stored.</summary>
	public bool BlocksFirst { get; set; }

	/// <summary>
	/// References a resource the engine loads with this one, and returns its name as the data has to have it. With an
	/// <paramref name="extension"/> the name can be written without one.
	/// </summary>
	public string AddReference( string name, string extension = null )
	{
		name = ResourceNames.Fix( name, extension );
		if ( name.Length == 0 ) return name;
		lock ( sync )
		{
			if ( name != ResourceName && !references.Contains( name ) ) references.Add( name );
		}
		return name;
	}

	/// <summary>Adds a block, and returns its index in the file when <see cref="BlocksFirst"/> (or -1).</summary>
	public int WriteBlock( string name, byte[] data, int alignment = 16 )
	{
		blocks.Add( (name, data, alignment) );
		return BlocksFirst ? blocks.Count - 1 : -1;
	}

	/// <summary>Adds a KV3 block, referencing the resources it names (<see cref="Kv3Format.Resource"/>).</summary>
	public int WriteBlock( string name, Kv3Value value, Guid? format = null )
	{
		foreach ( var reference in Kv3Format.References( value ) ) AddReference( reference );
		return WriteBlock( name, Kv3BinaryWriter.Write( value, format ?? Kv3Format.Generic ) );
	}

	/// <summary>Makes a KV3 value the resource's own data, referencing the resources it names.</summary>
	public void WriteData( Kv3Value value, Guid? format = null )
	{
		foreach ( var reference in Kv3Format.References( value ) ) AddReference( reference );
		Data.Write( Kv3BinaryWriter.Write( value, format ?? Kv3Format.Generic ) );
	}

	/// <summary>A fact about the asset for tools to show, which the engine doesn't use.</summary>
	public void SetEditData( string name, int value ) => info.Ints.Add( (name, value) );

	public void SetEditData( string name, float value ) => info.Floats.Add( (name, value) );

	public void SetEditData( string name, string value ) => info.Strings.Add( (name, value) );

	/// <summary>A file that belongs with the source but doesn't affect the output (the scene a mesh was exported from).</summary>
	public void AddRelated( string path ) => AddRelated( path, "" );

	/// <summary>A file the game reads itself, which is published with this resource.</summary>
	public void AddRelatedGameFile( string path ) => AddRelated( path, "*" );

	void AddRelated( string path, string prefix )
	{
		var file = Session.Options.Mounts.Locate( Local( path ), HomeMod );
		var entry = (file.RelativePath.ToLowerInvariant(), prefix + ModName( file.Mod ));
		lock ( sync )
		{
			if ( !info.Related.Contains( entry ) ) info.Related.Add( entry );
		}
	}

	/// <summary>
	/// Compiles another resource from <paramref name="data"/> as part of this one, named by its path in the mounts, and
	/// references it. Returns its name, or null if it failed, which fails this one too.
	/// </summary>
	/// <param name="arguments">Settings for it, each with a number that changes when its value does.</param>
	public string CompileChild( string path, byte[] data, params ReadOnlySpan<(string Name, object Value, uint Fingerprint)> arguments )
	{
		var options = Session.Options;
		var compiler = options.CompilerFor( Path.GetExtension( path ) ) ?? throw new CompileException( $"Nothing compiles {path}" );
		var file = ChildFile( path );
		var fingerprint = CompileSession.Checksum( data );
		if ( options.KeepCurrentChildren && arguments.IsEmpty && CurrentCheck.Check( options, file.FullPath, asChild: true, fingerprint ) is { Current: true } kept )
			return KeepChild( file, compiler, kept.Info );

		var child = new CompileContext( Session, this, compiler, file, data, fingerprint, true );
		foreach ( var (name, value, number) in arguments ) child.given[name] = (value, number);
		if ( !child.Run( [] ) )
		{
			failed = true;
			return null;
		}

		lock ( sync ) info.Children.Add( child.ResourceName );
		return AddReference( child.ResourceName );
	}

	/// <summary>What the child's compile would have said this depends on.</summary>
	string KeepChild( ContentFile file, TypeCompiler compiler, EditInfo child )
	{
		foreach ( var input in child.MoreInputs ) Record( Session.Options.Mounts.Locate( input.Path, input.Mod ), input.Checksum, input.Flags );
		for ( var context = this; context is not null; context = context.parent )
		{
			foreach ( var special in child.Special ) context.AddSpecial( special );
			foreach ( var argument in child.Arguments.Where( x => x.Name != InputArgument ) ) context.AddArgument( argument.Name, argument.Type, argument.Fingerprint, argument.Default );
		}

		var name = ResourceNames.Fix( Path.ChangeExtension( file.RelativePath, compiler.Extension ) );
		lock ( sync ) info.Children.Add( name );
		return AddReference( name );
	}

	/// <summary>
	/// Needs a resource made from <paramref name="data"/> whose name says what's in it, so assets that need the same one can
	/// share it. It's compiled as part of this one, or by whoever runs this compile (<see cref="CompileOptions.DeclareChildren"/>).
	/// Returns its name, or null if it failed.
	/// </summary>
	public string ShareChild( string path, byte[] data )
	{
		if ( parent is not null || !Session.Options.DeclareChildren ) return CompileChild( path, data );

		var file = ChildFile( path );
		Session.Add( new DeclaredChild( file.FullPath, data ) );

		// Assets in other mounts that need it have their own, which is the same
		AddCompiledRead( file, Session.Options.Mounts.Find( file.FullPath + "_c" ), orderOnly: false );
		return AddReference( file.RelativePath );
	}

	ContentFile ChildFile( string path )
	{
		var mounts = Session.Options.Mounts;
		if ( Path.IsPathFullyQualified( path ) ) return mounts.Describe( path );
		return new ContentFile( mounts.Mounts.Last( x => x.Mod == Source.Mod ).Path + path, Source.Mod, path );
	}

	// How it went

	public void Warning( string message, string node = null ) => Session.Report( new( CompileSeverity.Warning, Source.FullPath, message, node ) );

	/// <summary>The compile goes on, to find anything else that's wrong, and fails at the end.</summary>
	public void Error( string message, string node = null )
	{
		failed = true;
		Session.Report( new( CompileSeverity.Error, Source.FullPath, message, node ) );
	}

	internal bool Run( IReadOnlyList<string> alternatives )
	{
		try
		{
			if ( !IsChild && !Describing )
				info.Special.Add( new EditSpecial( CompileSession.CompiledReadsName, CompileSession.CompiledReadsCompiler, CompileSession.CompiledReadsVersion, 0 ) );
			foreach ( var (name, version) in Compiler.Versions ) AddSpecial( name, version );

			// A file that would make this asset instead has it compiled again when it appears
			foreach ( var alternative in alternatives )
			{
				if ( !string.Equals( alternative, Source.RelativePath, StringComparison.OrdinalIgnoreCase ) ) AddInput( alternative, optional: true );
			}
			AddArgument( InputArgument, "BinaryBlobArg", input is null ? 0 : inputFingerprint, 0 );

			if ( Session.Options.Host?.Compile( this ) != true && !failed )
				Compiler.Compile( this );
			if ( failed ) return false;
			if ( !Describing ) Session.Add( Finish() );
			return true;
		}
		catch ( CompileException exception )
		{
			Error( exception.Message );
		}
		catch ( Exception exception ) when ( exception is not OperationCanceledException )
		{
			Error( $"{Compiler.Identifier} failed: {exception}" );
		}
		return false;
	}

	CompiledOutput Finish()
	{
		var guid = default( Guid );
		if ( File.Exists( Source.FullPath + ".meta" ) )
		{
			if ( !IsChild ) AddRelated( Source.FullPath + ".meta" );
			guid = MetaGuid( Session.ReadFile( Source.FullPath + ".meta" ) );
		}
		SetEditData( EditInfo.GeneratedName, IsChild && HasInput ? 1 : 0 );

		// Whatever it read, it's made from its source
		if ( !HasInput && !(IsChild ? moreInputs : inputs).ContainsKey( Source.FullPath.ToLowerInvariant() ) ) AddInput( Source.FullPath );

		// What it made itself isn't something it was made from
		foreach ( var made in Session.Outputs.Where( x => x.IsChild ) )
		{
			foreach ( var key in inputs.Where( x => x.Value.Input.Flags.HasFlag( InputFlags.Game ) && string.Equals( x.Value.Input.Path, made.Path, StringComparison.OrdinalIgnoreCase ) ).Select( x => x.Key ).ToList() )
				inputs.Remove( key );
		}
		info.Inputs.AddRange( inputs.Values.Select( x => x.Input ) );
		info.MoreInputs.AddRange( moreInputs.Values.Select( x => x.Input ) );

		if ( BlocksFirst ) resource.Blocks.AddRange( blocks );
		if ( guid != default ) resource.Add( "GUID", guid.ToByteArray(), 4 );
		if ( references.Count > 0 ) resource.Add( "RERL", CompiledResource.References( references ), 8 );
		resource.Add( "REDI", info.ToBlock(), 8 );
		resource.Add( "DATA", Data.ToArray() );
		if ( !BlocksFirst ) resource.Blocks.AddRange( blocks );
		resource.Streaming = Streaming.ToArray();
		return new CompiledOutput( Source.Mod, ResourceName + "_c", resource.ToArray(), info,
			[.. inputs.Values.Concat( moreInputs.Values ).Select( x => x.Path )], IsChild );
	}

	/// <summary>The id the asset keeps when it's moved, or none.</summary>
	static Guid MetaGuid( byte[] meta )
	{
		try
		{
			using var json = JsonDocument.Parse( Text( meta ), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip } );
			return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty( "guid", out var guid ) && guid.TryGetGuid( out var id ) ? id : default;
		}
		catch ( JsonException )
		{
			return default;
		}
	}
}
