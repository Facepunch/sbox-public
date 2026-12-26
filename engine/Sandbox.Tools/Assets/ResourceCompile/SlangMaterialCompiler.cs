using Borealis.Shaders;
using NativeEngine;
using Sandbox.Resources;
using Borealis.Slang;
using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.IO.Hashing;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Editor;

/// <summary>
/// Every material (<c>.vmat</c>). A shader's features, texture inputs and texture processing are read from its module
/// (<see cref="MaterialInputs"/>): a Slang <c>.shader</c> is its own module, and a VFX one is read as the standalone module it
/// converts to (<see cref="PassConverter.ConvertStandalone"/>). The material is written as the native compiler wrote one
/// (<see cref="MaterialCompile"/>), its made textures compiled as children. There's no other material compiler: a material
/// whose shader can't be found or converted fails, saying why.
/// </summary>
[Expose]
[ResourceIdentity( "vmat" )]
internal class SlangMaterialCompiler : ResourceCompiler
{
	protected override async Task<bool> Compile()
	{
		var bytes = Context.ReadSource();
		if ( bytes is null ) return false;

		var material = VmatSource.Parse( System.Text.Encoding.UTF8.GetString( bytes ) );
		var shader = MaterialCompile.ShaderName( material.Shader );
		if ( shader is null )
		{
			Context.Fail( $"The material names no shader (\"{material.Shader}\")" );
			return true;
		}

		var roots = Roots( Context.AbsolutePath, Context.RelativePath );
		if ( (ModuleOnly( shader, roots ) ?? VfxSource( shader, roots )) is not var (modulePath, standsFor) )
		{
			Context.Fail( $"Cannot find the shader \"{shader}\" (a .shader source) in the game tree" );
			return true;
		}

		if ( ShaderFormat.IsVfxSourceFile( modulePath ) && PassConverter.Refuse( File.ReadAllText( modulePath ) ) is { } refused )
		{
			Context.Fail( $"The shader \"{standsFor}\" can't be read as a module: {refused}" );
			return true;
		}

		// A name standing for another shader (complex for standard) compiles as that one's material
		shader = standsFor;
		var relative = Context.RelativePath.Replace( '\\', '/' );

		var (module, _) = Module( modulePath, roots );
		var inputs = Inputs( module, material.Features );

		// The build compiles the material again when what it reads of the shader changes, not whenever the shader's bytes
		// do: an edit to its code alone makes the shader again, not every material using it (ShaderFingerprint). In a build
		// job that dependency stands for this read, which is no input then: any other read of the file still is one. Outside
		// one (the editor's own compiles) the shader's bytes are the dependency
		if ( ContentCompilerHost.InBuildJob )
		{
			var (name, fingerprint) = ShaderDependency( modulePath, roots, material.Features, out var sources );
			ContentCompilerHost.AddSpecialDependency( modulePath, ShaderSpecial, sources, name, fingerprint );
		}
		else
		{
			Context.AddCompileReference( shader );
		}

		// The material loads its shader when it loads, as a native one listed it: what ships the material (a package) ships the shader
		Context.AddRuntimeReference( shader );

		var compiled = MaterialCompile.Compile( material, relative, shader, inputs, file => roots.Exists( r => File.Exists( Path.Combine( r, file ) ) ), file => ImageSize( file, roots ) );

		foreach ( var prerequisite in compiled.Prerequisites ) Context.AddCompiledReference( prerequisite );

		// In a build job each generated texture is a source of its own, built once before every material declaring it and
		// again only when what it's made from changes: a shader edit recompiles the material's data, not its textures
		var root = roots[0];
		var inBuildJob = ContentCompilerHost.InBuildJob;
		if ( inBuildJob )
		{
			foreach ( var texture in compiled.Generated ) ContentCompilerHost.DeclareChildSource( Path.Combine( root, texture.Path ), Encoding.UTF8.GetBytes( texture.Definition ) );
		}

		if ( Context.Describing ) return true;

		// A compiled texture the material names must be in the game tree by now (built first, as a prerequisite), as the
		// native compiler requires: a material pointing at one that isn't fails rather than compiling without it
		foreach ( var prerequisite in compiled.Prerequisites )
		{
			var file = prerequisite + "_c";
			if ( roots.Exists( r => File.Exists( Path.Combine( r, file ) ) ) || FileSystem.Mounted?.FileExists( file ) == true ) continue;

			Context.Fail( $"Cannot find compiled texture \"{file}\" in the game tree" );
			return true;
		}

		// A compile of a material editor's unsaved edits (an in-memory replacement)
		var inMemory = !inBuildJob && Context is ResourceCompileContextImp imp && imp.TryReadOverrideInput( out _ );

		// Outside a build job, every generated texture, even after one fails: a compile of the material makes them all
		var texturesCompiled = true;
		foreach ( var texture in inBuildJob ? [] : compiled.Generated )
		{
			// An in-memory compile's go to disk, as a saved one's would: the renderer reads textures from files. One there
			// already is the same texture (its name is its definition's hash)
			if ( inMemory )
			{
				var stale = OlderThanItsImages( Path.Combine( root, texture.Path + "_c" ), texture.Definition, roots );
				if ( !stale && FileSystem.Mounted?.FileExists( texture.Path + "_c" ) == true ) continue;
				if ( AssetSystem.CompileResource( Path.Combine( root, texture.Path ), texture.Definition ) )
				{
					// One drawn already under this name is read again
					if ( stale ) Material.ReloadTextureFile( texture.Path );
					continue;
				}

				Context.Fail( $"Couldn't compile {texture.Path} for {shader}" );
				texturesCompiled = false;
				continue;
			}

			var child = Context.CreateChild( Path.Combine( root, texture.Path ) );
			child.SetInputData( texture.Definition );

			// On the job's own thread in a content worker, as an embedded resource compiles: the main thread, which every
			// managed compile in the worker runs on, goes on with other materials while this one's textures compress
			if ( !await child.CompileAsync() )
			{
				Context.Fail( $"Couldn't compile {texture.Path} for {shader}" );
				texturesCompiled = false;
				continue;
			}

			// Its image may have changed under the same name, which the material's own reload doesn't read again
			Material.ReloadTextureFile( texture.Path );
		}

		if ( !texturesCompiled ) return true;

		foreach ( var texture in compiled.Textures ) Context.AddRuntimeReference( texture );

		var data = Kv3Binary( compiled.Data );
		if ( data is null )
		{
			Context.Fail( $"Couldn't write the material's data for {shader}" );
			return true;
		}

		// The shader's vertex inputs, which the model compiler lays out the meshes of models using the material by (as the
		// native compiler writes a .shader's): without them a model falls back to the error shader's, position alone
		if ( compiled.VertexSignature is { } signature ) Context.AddEditData( "VSInputSignature", signature );

		// What only tools read, as the native compiler wrote it: the mapping tools find a material's hotspot rectangles by
		// its SubrectDefinition
		foreach ( var (key, value) in material.ToolAttributes ) Context.AddEditData( key, value );

		Context.ResourceVersion = 1; // VMAT_RESOURCE_VERSION_KV3
		Context.Data.Write( data );

		// The renderer reads an in-memory compile's data, not the file on disk, when the material reloads
		if ( inMemory ) MaterialSession.CompiledInMemory( relative, data );
		return true;
	}

	/// <summary>
	/// The folders a material's files are looked for in: its own content folder first, then the other active projects' (a
	/// material names another project's shader, textures and the like by their content path, as it does at run time), then
	/// the engine's core.
	/// </summary>
	static List<string> Roots( string materialAbsolute, string materialRelative )
	{
		var roots = new List<string>();
		var absolute = materialAbsolute.Replace( '\\', '/' );
		var relative = materialRelative.Replace( '\\', '/' );
		if ( absolute.EndsWith( relative, StringComparison.OrdinalIgnoreCase ) ) roots.Add( absolute[..^relative.Length] );

		foreach ( var project in Project.All.Where( p => p.Active && p.HasAssetsPath() ) )
		{
			var folder = project.GetAssetsPath();
			if ( !roots.Exists( r => SameFolder( r, folder ) ) ) roots.Add( folder );
		}

		if ( EngineFileSystem.Root?.GetFullPath( "/core" ) is { } core && !roots.Exists( r => SameFolder( r, core ) ) ) roots.Add( core );
		return roots;
	}

	/// <summary>A relative image's width and height, from the first root that has it; null when none has it or it isn't read.</summary>
	static (int Width, int Height)? ImageSize( string file, List<string> roots )
	{
		var path = roots.Select( r => Path.Combine( r, file ) ).FirstOrDefault( File.Exists );
		if ( path is null ) return null;
		try
		{
			return MaterialCompile.ImageSize( File.ReadAllBytes( path ) );
		}
		catch ( IOException )
		{
			return null;
		}
	}

	/// <summary>
	/// Whether a generated texture's compiled file is older than an image it's made from or that image's settings (its
	/// <c>.meta</c>): its name, a hash of how it's made, follows neither. False when it isn't there.
	/// </summary>
	static bool OlderThanItsImages( string compiled, string definition, List<string> roots )
	{
		if ( !File.Exists( compiled ) ) return false;
		var made = File.GetLastWriteTimeUtc( compiled );
		foreach ( System.Text.RegularExpressions.Match input in InputFileName.Matches( definition ) )
		{
			var file = input.Groups[1].Value;
			if ( file.StartsWith( '[' ) ) continue;
			var path = roots.Select( r => Path.Combine( r, file ) ).FirstOrDefault( File.Exists );
			if ( path is null ) continue;
			if ( File.GetLastWriteTimeUtc( path ) > made || File.GetLastWriteTimeUtc( path + ".meta" ) > made ) return true;
		}

		return false;
	}

	static readonly System.Text.RegularExpressions.Regex InputFileName = new( @"""m_fileName"" ""string"" ""([^""]*)""", System.Text.RegularExpressions.RegexOptions.Compiled );

	static bool SameFolder( string a, string b ) => Path.GetFullPath( a ).TrimEnd( '/', '\\' ).Equals( Path.GetFullPath( b ).TrimEnd( '/', '\\' ), StringComparison.OrdinalIgnoreCase );

	/// <summary>
	/// The module a material's shader is read from, found as a compile finds it (<see cref="Roots"/>), with the shader the
	/// material compiles for; null when there's none or it can't be read. For editing a material: what its schema is.
	/// </summary>
	internal static (PassModule Module, string Shader)? ModuleOf( string shader, string materialAbsolute, string materialRelative )
	{
		if ( MaterialCompile.ShaderName( shader ) is not { } name ) return null;
		var roots = Roots( materialAbsolute, materialRelative );
		if ( (ModuleOnly( name, roots ) ?? VfxSource( name, roots )) is not var (modulePath, standsFor) ) return null;
		if ( ShaderFormat.IsVfxSourceFile( modulePath ) && PassConverter.Refuse( File.ReadAllText( modulePath ) ) is not null ) return null;
		return (Module( modulePath, roots ).Module, standsFor);
	}

	/// <summary>
	/// What compiling <paramref name="text"/> as the material at <paramref name="materialAbsolute"/> makes, without compiling
	/// anything: its data and generated textures, and the folder those textures go under. Null when its shader can't be read.
	/// For editing a material: the textures its inputs are packed into.
	/// </summary>
	internal static (MaterialCompile Compiled, string Root)? Describe( string text, string materialAbsolute, string materialRelative )
	{
		var material = VmatSource.Parse( text ?? "" );
		if ( ModuleOf( material.Shader, materialAbsolute, materialRelative ) is not var (module, shader) ) return null;
		var roots = Roots( materialAbsolute, materialRelative );
		var compiled = MaterialCompile.Compile( material, materialRelative.Replace( '\\', '/' ), shader, Inputs( module, material.Features ),
			file => roots.Exists( r => File.Exists( Path.Combine( r, file ) ) ), file => ImageSize( file, roots ) );
		return (compiled, roots[0]);
	}

	/// <summary>
	/// The module of a shader only a module describes (as materialsystem2's <c>ShaderIsSlangModuleOnly</c> decides it): a
	/// Slang <c>.shader</c> in a root and no VFX one in front of it, where the shader would be or, for a name standing for another
	/// (<see cref="ShaderAliases"/>: complex is standard), where that one would be. With it, the shader the material compiles
	/// for: the one the name stands for. Null otherwise. A <c>.shader_c</c> without its <c>.shader</c> is a leftover (a build
	/// machine's or a checkout's from before the <c>.shader</c> went) and doesn't count, nor does a VFX <c>.shader</c> in the
	/// engine's own content folder: the engine's shaders are all Slang, so one there is left from an older engine.
	/// </summary>
	static (string Path, string Shader)? ModuleOnly( string shader, List<string> roots )
	{
		var standsFor = ShaderAliases.Resolve( shader );
		// A .shader in the way is a VFX source; a Slang one (told by content, ShaderFormat) is the module itself
		if ( roots.Exists( r => !ShaderFormat.IsEngineContent( r ) && (ShaderFormat.IsVfxSourceFile( Path.Combine( r, shader ) ) || ShaderFormat.IsVfxSourceFile( Path.Combine( r, standsFor ) )) ) ) return null;
		return roots.Select( r => ShaderFormat.SlangSourceBeside( Path.Combine( r, standsFor ) ) ).FirstOrDefault( p => p is not null ) is { } path ? (path, standsFor) : null;
	}

	/// <summary>
	/// The VFX <c>.shader</c> of a shader no module describes, in a root that isn't the engine's (one there is left from an
	/// older engine): where the shader would be or, for a name standing for another (<see cref="ShaderAliases"/>), where that
	/// one would be. With it, the shader the material compiles for: the name the file is found under. Null when there's none.
	/// </summary>
	static (string Path, string Shader)? VfxSource( string shader, List<string> roots )
	{
		var standsFor = ShaderAliases.Resolve( shader );
		foreach ( var root in roots.Where( r => !ShaderFormat.IsEngineContent( r ) ) )
		{
			foreach ( var name in new[] { shader, standsFor }.Distinct( StringComparer.OrdinalIgnoreCase ) )
			{
				var path = Path.Combine( root, name );
				if ( ShaderFormat.IsVfxSourceFile( path ) ) return (path, name);
			}
		}

		return null;
	}

	// Modules by path and roots, with the checksum of their sources (SourcesChecksum) and when that was last checked
	static readonly Dictionary<string, (PassModule Module, uint Checksum, long CheckedAt)> modules = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// How long a module's sources are trusted before they're checked again (a time and length read for each, and the
	/// includes found again): the materials of one shader compiled together, or a build's questions about them, check once.
	/// </summary>
	internal static long SourcesCheckMs { get; set; } = 1000;

	/// <summary>
	/// A module read once while its sources are unchanged (many materials share a shader), its includes found beside it and
	/// in the roots' shaders, with the checksum of its sources (<see cref="SourcesChecksum"/>): its file and every file it can
	/// include, so an edited header, or one found in front of it, reads it again. A VFX <c>.shader</c> is read as the
	/// standalone module it converts to.
	/// </summary>
	static (PassModule Module, uint Checksum) Module( string path, List<string> roots )
	{
		var key = string.Join( '\n', [Path.GetFullPath( path ), .. roots] );
		lock ( modules )
		{
			var now = Environment.TickCount64;
			if ( modules.TryGetValue( key, out var known ) )
			{
				if ( now - known.CheckedAt < SourcesCheckMs ) return (known.Module, known.Checksum);
				if ( SourcesChecksum( path, known.Module ) == known.Checksum )
				{
					modules[key] = known with { CheckedAt = now };
					return (known.Module, known.Checksum);
				}
			}

			// Every root's folders, there or not yet: a creator's first shaders folder in front of another root's is looked in from then on
			var folders = roots.SelectMany( r => new[] { Path.Combine( r, "shaders" ), r } ).ToList();
			var text = File.ReadAllText( path );
			PassModule module;
			if ( ShaderFormat.IsVfxSource( text ) )
			{
				folders.Insert( 0, Path.GetDirectoryName( Path.GetFullPath( path ) ) );
				module = PassModule.FromText( Path.GetFullPath( path ), PassConverter.ConvertStandalone( text, Path.GetFileNameWithoutExtension( path ) ), folders );
			}
			else
			{
				module = PassModule.FromText( Path.GetFullPath( path ), text, folders );
			}

			var checksum = SourcesChecksum( path, module );
			modules[key] = (module, checksum, now);
			return (module, checksum);
		}
	}

	/// <summary>
	/// The checksum of what a module is read from: its file and every file it can include as they're found now
	/// (<see cref="PassModule.IncludesNow"/>), each by path and contents.
	/// </summary>
	static uint SourcesChecksum( string path, PassModule module )
	{
		var hash = new XxHash3();
		void Add( string file )
		{
			hash.Append( Encoding.UTF8.GetBytes( Path.GetFullPath( file ).ToLowerInvariant() ) );
			hash.Append( BitConverter.GetBytes( FileChecksum( file ) ) );
		}

		Add( path );
		foreach ( var (include, _) in module.IncludesNow().OrderBy( i => i.Path, StringComparer.OrdinalIgnoreCase ) ) Add( include );
		return (uint)hash.GetCurrentHashAsUInt64();
	}

	static readonly Dictionary<string, (DateTime Written, long Length, uint Checksum)> fileChecksums = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>A file's bytes hashed, once while its time and length stay. A legacy include native embeds is its embedded text.</summary>
	static uint FileChecksum( string path )
	{
		// No file behind it (a Steam install ships the legacy folder empty): what the module read is the embedded text
		if ( LegacyShaders.IsEmbedded( path ) ) return LegacyShaders.EmbeddedText( path ) is { } text ? (uint)XxHash3.HashToUInt64( Encoding.UTF8.GetBytes( text ) ) : 0;

		var info = new FileInfo( path );
		var written = info.LastWriteTimeUtc;
		var length = info.Length;
		lock ( fileChecksums )
		{
			if ( fileChecksums.TryGetValue( path, out var known ) && known.Written == written && known.Length == length ) return known.Checksum;
			var checksum = (uint)XxHash3.HashToUInt64( File.ReadAllBytes( path ) );
			fileChecksums[path] = (written, length, checksum);
			return checksum;
		}
	}

	/// <summary>
	/// The compiler of the special dependency a material has on its shader (<see cref="ShaderFingerprint"/>).
	/// </summary>
	internal const string ShaderSpecial = Sandbox.ContentBuild.SpecialDependency.MaterialShader;

	static readonly JsonSerializerOptions fingerprintJson = new() { IncludeFields = true, NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };

	static readonly ConditionalWeakTable<MaterialInputs, StrongBox<uint>> fingerprints = new();

	/// <summary>
	/// Everything a material reads of its shader, hashed: its inputs serialized, every collection of them in the order it
	/// was read in. Once per inputs (a module's for some features).
	/// </summary>
	static uint Fingerprint( MaterialInputs inputs ) => fingerprints.GetValue( inputs, i => new StrongBox<uint>( (uint)XxHash3.HashToUInt64( JsonSerializer.SerializeToUtf8Bytes( i, fingerprintJson ) ) ) ).Value;

	/// <summary>
	/// The first part of a material's special dependency name: a material compiled before it changed (one without its shader
	/// in its runtime references) reads as unknown, so the build compiles it again. Change it when what a material's compile
	/// writes changes.
	/// </summary>
	const string DependencyVersion = Sandbox.ContentBuild.SpecialDependency.MaterialShaderVersion;

	/// <summary>
	/// The name and fingerprint of a material's special dependency on its shader (<see cref="ShaderFingerprint"/>), with the
	/// checksum of the shader's sources the fingerprint is of.
	/// </summary>
	internal static (string Name, uint Fingerprint) ShaderDependency( string modulePath, List<string> roots, IReadOnlyDictionary<string, int> features, out uint sources )
	{
		var (module, checksum) = Module( modulePath, roots );
		sources = checksum;
		var fingerprint = Fingerprint( Inputs( module, features ) );
		string[] parts = [DependencyVersion, modulePath, fingerprint.ToString( "x8" ), FeatureKey( features ), .. roots];
		return (string.Join( '|', parts.Select( EscapeName ) ), fingerprint);
	}

	/// <summary>A part of the dependency's name with the characters that separate its parts, or a report's fields, escaped.</summary>
	internal static string EscapeName( string part ) => part.Replace( "%", "%25" ).Replace( "|", "%7C" ).Replace( "\t", "%09" ).Replace( "\r", "%0D" ).Replace( "\n", "%0A" );

	/// <summary>
	/// The current fingerprint of a material's special dependency on its shader, named <c>version|module|fingerprint|features|roots...</c>
	/// (each part escaped, <see cref="EscapeName"/>) with the checksum of the shader's sources it compiled from (its file and
	/// includes, <see cref="SourcesChecksum"/>): the fingerprint it recorded while they're still those, otherwise that of what
	/// the material would read of the shader now. Null when it can't be read or is of another version, which compiles the
	/// material again.
	/// </summary>
	internal static uint? ShaderFingerprint( uint checksum, string name )
	{
		var parts = name.Split( '|' ).Select( Uri.UnescapeDataString ).ToArray();
		if ( parts.Length < 5 || parts[0] != DependencyVersion || !uint.TryParse( parts[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var recorded ) ) return null;

		try
		{
			// Most builds see the shader as it was: its sources' times answer without reading the module again
			var (module, sources) = Module( parts[1], [.. parts[4..]] );
			if ( sources == checksum ) return recorded;

			var features = parts[3].Split( ';', StringSplitOptions.RemoveEmptyEntries ).Select( f => f.Split( '=' ) ).ToDictionary( f => f[0], f => int.Parse( f[1], CultureInfo.InvariantCulture ) );
			return Fingerprint( Inputs( module, features ) );
		}
		// Gone or unreadable: the compile says why
		catch ( Exception )
		{
			return null;
		}
	}

	static readonly ConditionalWeakTable<PassModule, ConcurrentDictionary<string, MaterialInputs>> inputsByFeatures = new();

	/// <summary>
	/// A module's material inputs for a material's feature values, read once per module and feature values (most of a
	/// shader's materials set the same few): what <see cref="MaterialInputs.Read"/> makes of them depends on nothing else.
	/// </summary>
	static MaterialInputs Inputs( PassModule module, IReadOnlyDictionary<string, int> features )
	{
		return inputsByFeatures.GetOrCreateValue( module ).GetOrAdd( FeatureKey( features ), _ => MaterialInputs.Read( module, features ) );
	}

	static string FeatureKey( IReadOnlyDictionary<string, int> features ) => string.Join( ";", features.OrderBy( f => f.Key, StringComparer.Ordinal ).Select( f => $"{f.Key}={f.Value.ToString( CultureInfo.InvariantCulture )}" ) );

	/// <summary>KV3 text as the binary KV3 native resources keep in their data block.</summary>
	static byte[] Kv3Binary( string text )
	{
		var kv = EngineGlue.LoadKeyValues3( text );
		if ( kv.IsNull ) return null;

		try
		{
			return kv.Save();
		}
		finally
		{
			kv.DeleteThis();
		}
	}
}
