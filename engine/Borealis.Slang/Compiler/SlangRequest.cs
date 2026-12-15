using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Borealis.Slang.Native;

namespace Borealis.Slang;

/// <summary>
/// One Slang compile: a translation unit and its entry points, with vfx's options (vfx_vulkan's
/// <c>slang_shader_compiler.cpp</c>: entry point names kept, unscoped enums, scalar layout, column-major matrices, effect
/// annotations, uniformity validation, the same binding shifts and capabilities, Y inverted in vertex shaders, no
/// optimization when <see cref="SpirvOptimizer"/> runs vfx's recipe after). Every
/// file is read through <see cref="SlangFileSystem"/>, which applies the compiler's source rewrites.
/// </summary>
internal sealed unsafe class SlangRequest : IDisposable
{
	readonly IntPtr session;
	readonly IntPtr handle;
	readonly SlangFileSystem files;
	readonly Func<string, string> load;
	readonly bool validateUniformity;
	readonly string slangDirectory;
	readonly bool optimizeAfter;
	bool hasOfflineInlining;
	readonly int thread = Environment.CurrentManagedThreadId;
	int unit = -1;
	bool disposed;

	/// <summary>Annotations of every global the included files declared, by name.</summary>
	public Dictionary<string, Annotations> Annotations { get; } = new( StringComparer.Ordinal );

	/// <summary>
	/// A request on a session of the Slang in <paramref name="slangDirectory"/>, its own until disposed (<see cref="SlangApi.Rent"/>),
	/// searching <paramref name="searchPaths"/>. <paramref name="load"/> gets each file's full path and returns what Slang
	/// compiles of it.
	/// </summary>
	public SlangRequest( string slangDirectory, IReadOnlyList<string> searchPaths, IReadOnlyDictionary<string, string> defines, bool vertex, bool optimizeAfter, Func<string, string> load, bool validateUniformity = false )
	{
		this.load = load;
		this.validateUniformity = validateUniformity;
		this.slangDirectory = slangDirectory;
		this.optimizeAfter = optimizeAfter;
		using ( SlangCompiler.Zone( CompilePhase.Session ) ) session = SlangApi.Rent( slangDirectory );
		handle = SlangApi.CreateCompileRequest( session );
		files = new SlangFileSystem( Load );
		SlangApi.SetFileSystem( handle, files.Pointer );
		try
		{
			Options( searchPaths, defines, vertex, optimizeAfter, validateUniformity );
		}
		catch
		{
			Dispose();
			throw;
		}
	}

	void Options( IReadOnlyList<string> searchPaths, IReadOnlyDictionary<string, string> defines, bool vertex, bool optimizeAfter, bool validateUniformity )
	{
		var encoded = Arguments( searchPaths, defines, vertex, optimizeAfter, validateUniformity ).Select( a => Marshal.StringToCoTaskMemUTF8( a ) ).ToArray();
		try
		{
			fixed ( IntPtr* pointers = encoded )
			{
				if ( SlangApi.ProcessCommandLineArguments( handle, (byte**)pointers, encoded.Length ) < 0 )
					throw new ShaderCompileException( null, $"Slang rejected the compile options: {Diagnostics}" );
			}
		}
		finally
		{
			foreach ( var p in encoded ) Marshal.FreeCoTaskMem( p );
		}
	}

	/// <summary>
	/// The command line every request gets: vfx's options, then the search paths and defines. Without
	/// <paramref name="validateUniformity"/>, Slang's uniformity check is left out (see <see cref="SlangCompiler.ValidateUniformity"/>).
	/// </summary>
	internal static List<string> Arguments( IReadOnlyList<string> searchPaths, IReadOnlyDictionary<string, string> defines, bool vertex, bool optimizeAfter, bool validateUniformity = false )
	{
		var args = new List<string>
		{
			"-target", "spirv", "-profile", "spirv_1_5",
			"-fvk-use-entrypoint-name", "-unscoped-enum", "-force-glsl-scalar-layout", "-matrix-layout-column-major",
			"-enable-effect-annotations", "-validate-uniformity",
			// As vfx: implicit global, ?: deprecation, aliased bindless bindings, implicit conversion, unreachable code; and
			// undefined identifiers in #if, which vfx's own preprocessor accepts silently
			"-warnings-disable", "39019,30056,39001,30081,41000,15205",
			// vfx's binding shifts, the same in every set: b0 at 0, s0 at 14, t0 at 46, u0 at 174 (ShaderAbi)
			"-fvk-b-shift", "0", "all", "-fvk-s-shift", "14", "all", "-fvk-t-shift", "46", "all", "-fvk-u-shift", "174", "all",
		};

		foreach ( var capability in new[] { "spvDerivativeControl", "spvImageQuery", "spvImageGatherExtended", "spvSparseResidency", "spvMinLod", "spvGroupNonUniformArithmetic", "spvGroupNonUniformVote" } )
			args.AddRange( ["-capability", capability] );

		// As vfx: Slang's level picks nothing but the spirv-opt run its backend makes, so it's off when SpirvOptimizer runs
		// the recipe after
		if ( !validateUniformity ) args.Remove( "-validate-uniformity" );
		if ( optimizeAfter ) args.Add( "-O0" );
		if ( vertex ) args.Add( "-fvk-invert-y" );
		// A generated GPU-driven form's texture handles read Slang's bindless heap, kept apart from every set used (EmbeddedGpuDriven.MoveHeap)
		if ( defines.ContainsKey( EmbeddedGpuDriven.Define ) ) args.AddRange( ["-bindless-space-index", EmbeddedGpuDriven.HeapSet.ToString( System.Globalization.CultureInfo.InvariantCulture )] );
		foreach ( var path in searchPaths ) args.AddRange( ["-I", path] );
		foreach ( var (name, value) in defines ) args.Add( $"-D{name}={value}" );
		return args;
	}

	string Load( string path )
	{
		var full = Path.GetFullPath( path );
		if ( LegacyShaders.IsEmbedded( full ) )
		{
			// A legacy include, from the set native embeds, never the folder
			if ( LegacyShaders.EmbeddedText( full ) is null ) return null;
		}
		else if ( PathCase.Existing( full ) is { } existing ) full = existing;
		else
		{
			// Imports find x.slang, a module; a Slang x.shader is found too (a surface's instance unit imports its own shader this way)
			if ( !full.EndsWith( ".slang", StringComparison.OrdinalIgnoreCase ) ) return null;
			full = Path.ChangeExtension( full, ".shader" );
			if ( !ShaderFormat.IsSlangSourceFile( full ) ) return null;
		}

		return Rewrite( load( full ) );
	}

	/// <summary>
	/// Unchecked, Slang leaves <c>asDynamicUniform</c>'s marker in the code and its SPIR-V emitter refuses it: each text that
	/// uses it gets the identity it stands for (<see cref="SlangCompiler.Unchecked"/>), the unit and every file it includes
	/// or imports alike.
	/// </summary>
	string Rewrite( string source )
	{
		var text = OfflineInlining.Rewrite( source, optimizeAfter );
		hasOfflineInlining |= !ReferenceEquals( text, source );
		return validateUniformity || text is null || !text.Contains( "asDynamicUniform", StringComparison.Ordinal ) ? text : SlangCompiler.Unchecked( text );
	}

	/// <summary>Compile <paramref name="source"/> as the translation unit, reported as <paramref name="path"/>.</summary>
	public void AddSource( string path, string source )
	{
		OnItsThread();
		var name = Encoding.UTF8.GetBytes( Path.GetFileNameWithoutExtension( path ) + "\0" );
		var pathBytes = Encoding.UTF8.GetBytes( path + "\0" );
		var sourceBytes = Encoding.UTF8.GetBytes( Rewrite( source ) + "\0" );
		fixed ( byte* n = name, p = pathBytes, s = sourceBytes )
		{
			unit = SlangApi.AddTranslationUnit( handle, SlangApi.LanguageSlang, n );
			SlangApi.AddTranslationUnitSourceString( handle, unit, p, s );
		}
	}

	/// <summary>Check and reflect only: no code (a module alone has nothing to emit).</summary>
	public void SkipCodegen()
	{
		OnItsThread();
		SlangApi.SetCompileFlags( handle, SlangApi.CompileFlagNoCodegen );
	}

	/// <summary>Add an entry point of the translation unit; its index.</summary>
	public int AddEntryPoint( string name, StageKind stage )
	{
		OnItsThread();
		var bytes = Encoding.UTF8.GetBytes( name + "\0" );
		var kind = stage switch { StageKind.Vertex => SlangApi.StageVertex, StageKind.Compute => SlangApi.StageCompute, StageKind.Task => SlangApi.StageAmplification, StageKind.Mesh => SlangApi.StageMesh, _ => SlangApi.StagePixel };
		fixed ( byte* n = bytes ) return SlangApi.AddEntryPoint( handle, unit, n, kind );
	}

	/// <summary>Slang's diagnostics so far.</summary>
	public string Diagnostics
	{
		get
		{
			OnItsThread();
			return SlangApi.String( SlangApi.GetDiagnosticOutput( handle ) ) ?? "";
		}
	}

	/// <summary>Told a successful compile's diagnostics when there are any (its warnings), with the translation unit's path.</summary>
	public Action<string, string> Warned { get; set; }

	/// <summary>Compile; throws <see cref="ShaderCompileException"/> with Slang's diagnostics on failure.</summary>
	public void Compile( string path )
	{
		using var zone = SlangCompiler.Zone( CompilePhase.Slang );
		OnItsThread();
		// A typed module's own names read as written, without the prefix they compile under (PassSyntax.ReservedPrefix)
		if ( SlangApi.Compile( handle ) < 0 ) throw new ShaderCompileException( path, Diagnostics.Replace( PassSyntax.ReservedPrefix, "", StringComparison.Ordinal ) );
		if ( Warned is not null && Diagnostics is { Length: > 0 } diagnostics ) Warned( path, diagnostics );
	}

	/// <summary>
	/// The SPIR-V: the target's whole program, which is the one entry point each request adds (Slang emits SPIR-V for the
	/// whole program, so there's no per-entry code).
	/// </summary>
	public byte[] Code()
	{
		OnItsThread();
		var blob = IntPtr.Zero;
		if ( SlangApi.GetTargetCodeBlob( handle, 0, &blob ) < 0 ) return null;
		var spirv = SlangApi.ReadBlob( blob );
		if ( spirv is null || !optimizeAfter ) return spirv;

		using var zone = SlangCompiler.Zone( CompilePhase.Optimize );
		return SpirvOptimizer.Optimize( slangDirectory, spirv, hasOfflineInlining, out _ );
	}

	/// <summary>The program's reflection, as Slang's JSON.</summary>
	public string ReflectionJson()
	{
		OnItsThread();
		IntPtr blob;
		if ( SlangApi.ReflectionToJson( SlangApi.GetReflection( handle ), handle, &blob ) < 0 ) return null;
		var bytes = SlangApi.ReadBlob( blob );
		return bytes is null ? null : Encoding.UTF8.GetString( bytes );
	}

	/// <summary>
	/// The program's reflection handle, for <see cref="MaterialReflection"/> and <see cref="RecordReflection"/>, which take the
	/// request and read it within one call: what it points to goes with the request (<see cref="Dispose"/>).
	/// </summary>
	public IntPtr Reflection
	{
		get
		{
			OnItsThread();
			return SlangApi.GetReflection( handle );
		}
	}

	/// <summary>
	/// A request is made, compiled, read and destroyed only on the thread that rented its session (<see cref="SlangApi.Rent"/>),
	/// and not after it's destroyed: Slang resolves what it reflects through that thread's AST builder, and anywhere else reads
	/// another session's, or none; after <see cref="Dispose"/> its code, reflection and diagnostics are freed.
	/// </summary>
	void OnItsThread()
	{
		ObjectDisposedException.ThrowIf( disposed, this );
		if ( Environment.CurrentManagedThreadId != thread ) throw new InvalidOperationException( "A Slang request is used only on the compile thread that made it" );
	}

	/// <summary>
	/// Destroy the request and give its session back, once (a second session given back would let <see cref="SlangApi.DestroyOwn"/>
	/// tear a session down while another compiles).
	/// </summary>
	public void Dispose()
	{
		if ( disposed ) return;
		OnItsThread();
		disposed = true;
		SlangApi.DestroyCompileRequest( handle );
		files.Dispose();
		SlangApi.Return( session );
	}
}

/// <summary>A shader that didn't compile, with the compiler's messages.</summary>
public sealed class ShaderCompileException( string path, string errors ) : Exception( $"{path}: {errors}" )
{
	/// <summary>The shader's source file.</summary>
	public string Path { get; } = path;

	/// <summary>Slang's diagnostics, or the compiler's own message.</summary>
	public string Errors { get; } = errors;

	/// <summary>
	/// The files the compile read before it failed, where it says (<see cref="SlangCompiler.ReflectAsync(string, CompilePriority)"/>): the same files
	/// with the same contents fail the same way, unless one it looked for and didn't find appears. Empty otherwise.
	/// </summary>
	internal IReadOnlyList<string> Dependencies { get; init; } = [];
}
