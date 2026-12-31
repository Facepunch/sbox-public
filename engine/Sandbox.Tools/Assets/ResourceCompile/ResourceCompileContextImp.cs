using Sandbox.AssetCompiler;
using Sandbox.Resources;
using System;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Editor;

/// <summary>A compile as the editor's and projects' compilers see it.</summary>
class ResourceCompileContextImp : ResourceCompileContext
{
	/// <summary>The compile itself.</summary>
	internal CompileContext Compile { get; }

	public ResourceCompileContextImp( CompileContext compile )
	{
		Compile = compile;
		Data = new StreamWriter( x => compile.Data.Write( x ) );
		StreamingData = new StreamWriter( x => compile.Streaming.Write( x ) );
	}

	/// <summary>Whoever runs the compile makes the resources that can be shared.</summary>
	internal bool SharesChildren => Compile.Session.Options.DeclareChildren;

	/// <summary>Whoever runs the compile keeps what it depends on that its compiled file doesn't say.</summary>
	internal bool KeepsCovered => Compile.Session.Options.KeepsCovered;

	public override string AbsolutePath => Compile.Source.FullPath;
	public override string RelativePath => Compile.Source.RelativePath;

	/// <summary>
	/// The resource version can be important
	/// </summary>
	public override int ResourceVersion
	{
		get => Compile.ResourceVersion;
		set => Compile.ResourceVersion = value;
	}

	internal override unsafe int WriteBlock( string blockName, IntPtr data, int count ) =>
		Compile.WriteBlock( blockName, new ReadOnlySpan<byte>( (void*)data, count ).ToArray() );

	public override void AddRuntimeReference( string path )
	{
		try
		{
			Compile.AddReference( path );
		}
		catch ( ArgumentException )
		{
			// It isn't a resource's name (a full path)
		}
	}

	/// <summary>
	/// Add a reference that is needed to compile this resource, but isn't actually needed once compiled.
	/// </summary>
	public override void AddCompileReference( string path, bool optional = false )
	{
		if ( Describing || string.IsNullOrWhiteSpace( path ) ) return;

		// A missing optional file doesn't fail the compile, but compiles it again if it appears
		try
		{
			Compile.AddInput( path, optional );
		}
		catch ( CompileException exception )
		{
			Fail( exception.Message );
		}
	}

	/// <summary>
	/// Add a game file reference. This file will be included in packages but is not a native resource.
	/// These files are tracked as additional related files and will be packaged, but won't be loaded as resources.
	/// </summary>
	public override void AddGameFileReference( string path )
	{
		if ( !string.IsNullOrWhiteSpace( path ) ) Compile.AddRelatedGameFile( path );
	}

	public override void AddCompiledReference( string path )
	{
		if ( !string.IsNullOrWhiteSpace( path ) ) Compile.AddCompiledRead( path );
	}

	public override bool Describing => Compile.Describing;

	internal override void AddEditData( string name, string value ) => Compile.SetEditData( name, value );

	internal override void Fail( string error )
	{
		if ( System.IO.Path.GetExtension( AbsolutePath ).Equals( ".vmat", StringComparison.OrdinalIgnoreCase ) ) MaterialSession.ReportCompileError( AbsolutePath, error );
		Compile.Error( error );
	}

	public override Child CreateChild( string path ) => new ChildImplementation( Compile, path );

	/// <summary>
	/// Read the source, either from in memory, or from disk
	/// </summary>
	public override byte[] ReadSource()
	{
		try
		{
			return Compile.ReadSource();
		}
		catch ( Exception exception ) when ( exception is CompileException or System.IO.IOException or UnauthorizedAccessException )
		{
			Compile.Warning( $"Couldn't read it: {exception.Message}" );
			return null;
		}
	}

	internal bool TryReadOverrideInput( out byte[] data )
	{
		data = Compile.HasInput ? Compile.ReadSource() : null;
		return data is not null;
	}

	/// <summary>
	/// Load the json and scan it for paths or any embedded resources.
	/// Returns modified Json, which your compiler should use instead.
	/// </summary>
	public override string ScanJson( string jsonString )
	{
		var docOptions = new JsonDocumentOptions();
		docOptions.MaxDepth = 512;
		docOptions.CommentHandling = JsonCommentHandling.Skip;

		var serializeOptions = new JsonSerializerOptions( JsonSerializerOptions.Default );
		serializeOptions.MaxDepth = 512;

		JsonNode node;

		try
		{
			node = JsonNode.Parse( jsonString, default, docOptions );
		}
		catch ( System.Exception e )
		{
			Log.Warning( e, $"Couldn't s json [{AbsolutePath}]" );
			return jsonString;
		}

		RecurseJsonNodes( node );

		return node.ToJsonString( serializeOptions );
	}

	private void RecurseJsonNodes( JsonNode element )
	{
		if ( element is null )
			return;

		if ( element is JsonArray array )
		{
			// This is a copy cause it's modified during enumuration, specifically for embedded resources below
			foreach ( var e in array.ToList() )
			{
				RecurseJsonNodes( e );
			}
		}

		if ( element is JsonObject jsonobj )
		{
			//
			// These are file references that should be packaged but aren't native resources
			//
			if ( jsonobj["$reference_type"]?.GetValue<string>() == Sandbox.FileReference.ReferenceTypeName )
			{
				var reference = JsonSerializer.Deserialize<Sandbox.FileReference>( jsonobj );
				if ( !string.IsNullOrWhiteSpace( reference.Path ) )
				{
					AddGameFileReference( reference.Path );
					Log.Trace( $"AddGameFileReference: {reference.Path}" );
				}
				return; // Don't recurse into this object further
			}

			foreach ( var e in jsonobj )
			{
				// Serialized type and graph node identifiers can look like asset paths.
				if ( ResourceJsonMetadata.IsTypeMetadata( jsonobj, e.Key ) )
					continue;

				//
				// An object with a $compiler has been found. 
				// This is an embedded resource definition.
				// Process it via ResourceCompiler.
				//
				if ( e.Key == "$compiler" )
				{
					EmbeddedResource serialized;
					try
					{
						serialized = JsonSerializer.Deserialize<EmbeddedResource>( jsonobj );
					}
					catch ( System.Exception exception )
					{
						Fail( $"Couldn't read an embedded resource: {exception.Message}" );
						continue;
					}

					if ( string.IsNullOrWhiteSpace( serialized.ResourceCompiler ) ) continue;

					var allCompilers = EditorTypeLibrary.GetTypes<ResourceCompiler>();

					var compilerType = allCompilers
										.Where( x => x.Attributes
											.OfType<ResourceCompiler.ResourceIdentityAttribute>()
											.Any( y => y.Name == serialized.ResourceCompiler ) )
											.FirstOrDefault();

					// Embedded resources made where they're used ("embed") have no compiler
					if ( compilerType is null ) continue;

					var compiler = compilerType.Create<ResourceCompiler>();
					if ( compiler is not null )
					{
						compiler.SetContext( this );

						if ( compiler.CompileEmbeddedInternal( ref serialized ) )
						{
							jsonobj.ReplaceWith( JsonSerializer.SerializeToElement( serialized ) );
						}
					}
				}

				RecurseJsonNodes( e.Value );
			}
		}

		//
		// If this is a string, it might be a filename
		//
		if ( element.GetValueKind() == JsonValueKind.String )
		{
			var str = element.ToString()?.Trim( '"' );

			if ( string.IsNullOrWhiteSpace( str ) )
				return;

			var extension = System.IO.Path.GetExtension( str );
			if ( string.IsNullOrWhiteSpace( extension ) )
				return;

			// An asset's file type, compiled or not: a game resource's, or the engine's (an image's compiles to nothing)
			var type = extension[1..];
			if ( type.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ) type = type[..^2];
			if ( !_assetTypes.TryGetValue( type, out var main ) )
				_assetTypes[type] = main = AssetSystem.IsGameResource( type ) ? type : AssetTypeInfo.ForExtension( type )?.Extension;
			if ( main is null )
				return;

			if ( !_mountedPaths.TryGetValue( str, out var relative ) )
				_mountedPaths[str] = relative = MountedPath( str );

			if ( relative is not null )
			{
				// If the file type doesn't compile to a file (like images don't) then
				// we should just add it as a compile reference.
				// If we use AddRuntimeReference it's going to try to load it when this
				// resource loads. But if it's an image etc, it won'#t be able to, you'll end
				// up with loads of Error loading resource file "textures/sprites/zombie_elite/zombie_elite_00.jpg_c"
				if ( AssetTypeInfo.ForExtension( type )?.IsImage == true )
				{
					AddCompileReference( str );
					Log.Trace( $"AddCompileReference: {str}" );
				}
				else
				{
					// The asset's path: where the mounts have it, with its type's extension
					var path = System.IO.Path.ChangeExtension( relative, main ).NormalizeFilename( false );
					AddRuntimeReference( path );
					Log.Trace( $"AddRuntimeReference: {str} {path}" );
				}
			}
			else if ( !str.Contains( ':' ) && string.Equals( type, main, StringComparison.OrdinalIgnoreCase ) )
			{
				// A value like "prop:models/wheel.vmdl" is a spawn ident, even though it ends in a model extension.
				// A missing file is taken for an asset by its type's main extension only (a .vmdl, not a .png or .wav)
				// the asset system finds the asset once there is one, so this doesn't depend on which of them compiles first
				// (we're really just guessing this is an asset path, is there a better way to do this?)
				AddRuntimeReference( str );
				Log.Trace( $"RegisterUnrecognizedReference: {str} (Type: {main})" );
			}
		}
	}


	// A scan meets the same paths and file types many times, and each lookup goes to every mount or to native
	readonly Dictionary<string, string> _assetTypes = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<string, string> _mountedPaths = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Where the mounts (generated resources' too) have an asset's file: its path in the root that has it (a later
	/// root's shadowing an earlier one's), or null if none does. A compiled file is an asset's by its absolute path only,
	/// as the asset system knows them.
	/// </summary>
	static string MountedPath( string path )
	{
		if ( System.IO.Path.IsPathFullyQualified( path ) )
			return System.IO.File.Exists( path ) ? FileSystem.Mounted?.GetRelativePath( path )?.TrimStart( '/' ) : null;

		if ( path.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) )
			return null;

		return FileSystem.Mounted?.FileExists( path ) == true ? path.TrimStart( '/', '\\' ) : null;
	}

	class ChildImplementation( CompileContext parent, string path ) : Child
	{
		byte[] input;

		public override bool Compile() => parent.CompileChild( path, input ?? throw new InvalidOperationException( $"{path} was given nothing to compile" ) ) is not null;

		internal override Task<bool> CompileAsync() => ContentCompilerHost.CompileChild( Compile );

		public override void SetInputData( string data ) => input = Encoding.UTF8.GetBytes( data );
	}

	sealed class StreamWriter( Action<byte[]> write ) : DataStream
	{
		public override void Write( byte[] bytes ) => write( bytes );
	}
}
