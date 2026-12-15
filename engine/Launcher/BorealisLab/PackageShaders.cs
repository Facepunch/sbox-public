using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Content;
using Borealis.Shaders;
using Borealis.Slang;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using GpuDevice = Borealis.Vulkan.Device;

namespace Sandbox.BorealisLab;

/// <summary>
/// <c>-package-shaders folder -package-roots "a;b" [-package-draw] [-package-filter name]</c>: every package <c>.shader_c</c>
/// under the roots (workshop items, the download cache) read as Borealis.Vulkan reads an outdated one, then sorted: what its
/// embedded source is (geometry or tessellation stage, compute, a pixel stage), whether the pass module made from it compiles
/// (today's route; unchecked as the device compiles it, <c>-package-validate</c> for Slang's uniformity check) and how long
/// that took, and whether <see cref="ShaderConverter"/> makes a surface of it (<see cref="ShaderConverter.ReconstructEmbedded"/>)
/// that compiles. <c>-package-draw</c> also draws each surface that compiles beside its <c>.shader_c</c> on a Borealis.Vulkan
/// device, with the rope's textures in every texture. <c>-package-list file</c> takes only the files it names (one path a
/// line), <c>-package-skip-today</c> leaves the module compile out, <c>-package-skip-surfaces</c> the surface conversion;
/// <c>-package-threads n</c> surveys n files at once (the cores by default); <c>-package-attributes "variable=x,y,z,w;..."</c> sets
/// those variables on each material drawn from its module (what its game would set). Writes <c>results.tsv</c>, the converted surfaces and
/// the pictures into the folder. Nothing of the engine starts.
/// </summary>
internal static class PackageShaders
{
	public static bool Requested => Args.String( "-package-shaders" ) is not null;

	sealed record Row( string Path, string Root, string Name )
	{
		public string Abi = "", Programs = "", Kind = "", Today = "", Seconds = "", Convert = "", Surface = "", Picture = "", Drawn = "", Notes = "";
		public string SurfacePath, ModulePath;
	}

	public static int Run()
	{
		var folder = Path.GetFullPath( Args.String( "-package-shaders" ) );
		Directory.CreateDirectory( folder );
		var game = ContentFiles.FindGame();
		var core = game.Roots.First( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );
		var shaders = Path.Combine( core, "shaders" );
		var native = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );
		var filter = Args.String( "-package-filter" );

		// The modules compile as the device compiles them (unchecked), or with -package-validate with Slang's uniformity check
		var validate = Args.Has( "-package-validate" );

		// -package-list file: only the .shader_c files it names, one path a line (an earlier run's surfaces that compiled)
		var list = Args.String( "-package-list" ) is { } listFile ? new HashSet<string>( File.ReadAllLines( listFile ).Select( l => Path.GetFullPath( l.Trim() ) ), StringComparer.OrdinalIgnoreCase ) : null;

		var rows = new List<Row>();
		foreach ( var root in (Args.String( "-package-roots" ) ?? "").Split( ';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ) )
		{
			foreach ( var file in Directory.EnumerateFiles( root, "*.shader_c", SearchOption.AllDirectories ).Order( StringComparer.OrdinalIgnoreCase ) )
			{
				var name = Path.GetFileName( file ).Split( '.' )[0];
				if ( filter is not null && !name.Contains( filter, StringComparison.OrdinalIgnoreCase ) ) continue;
				if ( list is not null && !list.Contains( Path.GetFullPath( file ) ) ) continue;
				rows.Add( new Row( file, Path.GetFullPath( root ), name ) );
			}
		}

		var compilers = new Dictionary<string, SlangCompiler>( StringComparer.OrdinalIgnoreCase );
		SlangCompiler CompilerFor( string root )
		{
			if ( !compilers.TryGetValue( root, out var compiler ) )
				compilers[root] = compiler = new SlangCompiler( native, [shaders, root] ) { CacheFolder = Path.Combine( folder, "cache" ), ValidateUniformity = validate };
			return compiler;
		}

		var converted = Path.Combine( folder, "converted" );
		var modules = Path.Combine( folder, "modules" );
		Directory.CreateDirectory( converted );
		Directory.CreateDirectory( modules );

		Parallel.ForEach( rows, new ParallelOptions { MaxDegreeOfParallelism = Math.Max( 1, Args.Int( "-package-threads", Environment.ProcessorCount ) ) }, row =>
		{
			try
			{
				SlangCompiler compiler;
				lock ( compilers ) compiler = CompilerFor( row.Root );
				Survey( row, compiler, shaders, converted, modules );
			}
			catch ( Exception e )
			{
				row.Notes += $"failed: {e.GetType().Name}: {Flat( e.Message )}";
			}

			Console.WriteLine( $"{row.Name}\t{row.Kind}\t{row.Today}\t{row.Seconds}\t{row.Convert}\t{row.Surface}" );
		} );

		if ( Args.Has( "-package-draw" ) ) Draw( rows, folder );
		if ( Args.Has( "-package-draw-modules" ) ) DrawModules( rows, folder );

		var lines = new List<string> { "path\tname\tabi\tprograms\tkind\ttoday\tseconds\tconvert\tsurface\tpicture\tdrawn\tnotes" };
		lines.AddRange( rows.Select( r => string.Join( '\t', r.Path, r.Name, r.Abi, r.Programs, r.Kind, r.Today, r.Seconds, r.Convert, r.Surface, r.Picture, r.Drawn, r.Notes ) ) );
		File.WriteAllLines( Path.Combine( folder, "results.tsv" ), lines );
		Console.WriteLine( $"Package shaders: {rows.Count} files, results in {folder}" );
		return 0;
	}

	static void Survey( Row row, SlangCompiler compiler, string shaders, string converted, string modules )
	{
		var shader = Borealis.Source2.Shaders.Source2ShaderReader.LoadOutdated( row.Path );
		var source = shader.EmbeddedSource;
		row.Abi = shader.Outdated is null ? "current" : "outdated";
		row.Programs = source is null ? "" : string.Join( ' ', source.Keys.Select( k => k.Replace( "VFX_PROGRAM_", "" ) ).Order() );
		var features = (shader.Features?.StaticCombos ?? []).Select( c => (c.Name, c.Min, c.Max) ).ToList();

		if ( source is null ) row.Kind = "no source";
		else if ( source.Keys.Any( k => k is "VFX_PROGRAM_GS" ) ) row.Kind = "geometry";
		else if ( source.Keys.Any( k => k is "VFX_PROGRAM_HS" or "VFX_PROGRAM_DS" ) ) row.Kind = "tessellation";
		else if ( source.ContainsKey( "VFX_PROGRAM_CS" ) && !source.ContainsKey( "VFX_PROGRAM_PS" ) ) row.Kind = "compute";
		else if ( source.ContainsKey( "VFX_PROGRAM_PS" ) ) row.Kind = "pixel";
		else row.Kind = "other";
		// No source: the stand-in the engine draws instead (PassModules.StandInSource), if any
		var standIn = source is null;
		if ( standIn ) source = PassModules.StandInSource( shader );
		if ( source is null ) return;

		// Today's route: the pass module made from the embedded source
		var stem = Regex.Replace( row.Name, "[^a-zA-Z0-9_]", "_" );
		if ( PassConverter.RefuseEmbedded( source ) is { } refused ) row.Today = "refused: " + refused;
		else if ( Args.Has( "-package-skip-today" ) ) row.Today = "not checked";
		else
		{
			var path = Path.Combine( modules, $"{stem}_{Hash( row.Path )}.shader" );
			var text = PassConverter.FromEmbedded( source, features, stem );
			File.WriteAllText( path, text );
			row.ModulePath = path;
			var timer = System.Diagnostics.Stopwatch.StartNew();
			var errors = PassConversion.Compile( compiler, PassModule.FromText( path, text, [shaders, row.Root] ), out var stages );
			row.Seconds = timer.Elapsed.TotalSeconds.ToString( "F1", System.Globalization.CultureInfo.InvariantCulture );
			row.Today = (standIn ? "stand-in " : "") + (errors is null ? $"compiles ({stages})" : "fails: " + FirstError( errors ));
			if ( standIn ) row.Notes = string.Join( "; ", PassConverter.Notes( text ) );
			if ( errors is not null ) File.WriteAllText( Path.ChangeExtension( path, ".errors.txt" ), errors );
		}

		if ( row.Kind != "pixel" || Args.Has( "-package-skip-surfaces" ) ) return;

		// The converter over the .shader made again from the embedded source
		var reconstructed = ShaderConverter.ReconstructEmbedded( source, features );
		var surfaceName = $"{stem}_{Hash( row.Path )}";
		File.WriteAllText( Path.Combine( converted, surfaceName + ".shader.txt" ), reconstructed );
		var result = ShaderConverter.Convert( reconstructed, stem, include => Include( include, shaders, row.Root ) );
		row.Notes = string.Join( "; ", result.Notes );
		if ( result.Source is null )
		{
			row.Convert = "no";
			return;
		}

		row.Convert = result.Notes.Count == 0 ? "clean" : "with notes";
		var surfacePath = Path.Combine( converted, surfaceName + ".shader" );
		File.WriteAllText( surfacePath, result.Source );
		try
		{
			var compiled = compiler.CompileSurface( surfacePath );
			row.Surface = $"compiles ({compiled.Passes.Count} passes)";
			row.SurfacePath = surfacePath;
		}
		catch ( Borealis.Slang.ShaderCompileException e )
		{
			row.Surface = "fails: " + FirstError( e.Errors );
			File.WriteAllText( Path.ChangeExtension( surfacePath, ".errors.txt" ), e.Errors );
		}
	}

	static string Include( string include, string shaders, string root ) => LegacyShaders.ReadInclude( include, [shaders, root] );

	/// <summary>Each surface that compiled beside its <c>.shader_c</c>, on a device with the shader's package as content.</summary>
	static void Draw( List<Row> rows, string folder )
	{
		var pictures = Path.Combine( folder, "pictures" );
		Directory.CreateDirectory( pictures );

		using var gpu = GpuDevice.Create( new DeviceOptions
		{
			ApplicationName = "Borealis Lab package shaders",
			Validation = Args.Has( "-validation" ),
			Presentation = false,
			Message = m => { if ( m.Severity == MessageSeverity.Error ) Console.WriteLine( $"Borealis.Vulkan: {m.Severity} {m.Text}" ); },
		} );

		var previous = RenderHost.Current;
		try
		{
			foreach ( var row in rows.Where( r => r.SurfacePath is not null ) )
			{
				try
				{
					// The .shader_c by a plain name in a content root of its own (the download cache names files name.hash.shader_c)
					var stage = Path.Combine( folder, "content", Path.GetFileNameWithoutExtension( row.SurfacePath ) );
					var relative = Path.GetRelativePath( row.Root, row.Path ).Replace( '\\', '/' );
					relative = Regex.Replace( relative, @"\.[0-9a-f]{12,16}\.shader_c$", ".shader_c" );
					Directory.CreateDirectory( Path.GetDirectoryName( Path.Combine( stage, relative ) ) );
					File.Copy( row.Path, Path.Combine( stage, relative ), true );

#pragma warning disable CA2000 // Disposed at the end of the iteration (the analyzer loses it through the render host)
					using var device = new BackendDevice( gpu );
#pragma warning restore CA2000
					device.Content.Add( stage );
					device.Surfaces.ConvertShaders = false;
					device.Surfaces.AddFolder( Path.Combine( device.Content.Roots[0], "shaders" ) );
					string error = null;
					device.Surfaces.Error = m => error ??= m;
					RenderHost.Current = new BackendRenderHost( device );

					var shaderPath = Path.ChangeExtension( relative, ".shader" );
					var classic = (BackendMaterial)((Borealis.GpuDevice)device).CreateMaterial( $"{row.Name} (.shader)", shaderPath );
					if ( classic.Shader is null )
					{
						row.Picture = "the .shader_c doesn't load here";
						continue;
					}

					var color = SurfaceParity.Rope( device ).Color;
					var textures = new Dictionary<string, string>();
					foreach ( var variable in classic.Shader.Programs.Where( p => p is not null ).SelectMany( p => p.Variables ).Where( v => v.Name.StartsWith( "g_t", StringComparison.Ordinal ) ) ) textures[variable.Name] = color;
					foreach ( var (variable, path) in textures ) classic.SetTexture( variable, (BackendTexture)device.LoadTexture( path ) );

					using var surface = device.Surfaces.CreateMaterial( row.SurfacePath, textures, null, $"{row.Name} (surface)" ) as SurfaceMaterial;
					if ( surface is null )
					{
						row.Picture = "surface material not made: " + Flat( error ?? "" );
						continue;
					}

					var a = SurfaceParity.Render( device, classic );
					var b = SurfaceParity.Render( device, surface );
					var (mean, max, over, diff) = SurfaceParity.Compare( a, b );
					var name = Path.GetFileNameWithoutExtension( row.SurfacePath );
					SurfaceParity.Save( a, Path.Combine( pictures, name + "-shader.png" ) );
					SurfaceParity.Save( b, Path.Combine( pictures, name + "-surface.png" ) );
					SurfaceParity.Save( diff, Path.Combine( pictures, name + "-diff.png" ) );
					var blank = a.All( p => p.r == a[0].r && p.g == a[0].g && p.b == a[0].b );
					row.Picture = $"mean {mean:F2} max {max} over8 {over}{(blank ? " (shader side blank)" : "")}";
				}
				catch ( Exception e )
				{
					row.Picture = $"failed: {e.GetType().Name}: {Flat( e.Message )}";
				}

				Console.WriteLine( $"{row.Name}\tpicture\t{row.Picture}" );
			}
		}
		finally
		{
			gpu.WaitIdle();
			RenderHost.Current = previous;
		}
	}

	/// <summary>
	/// Each file whose module compiled, drawn the way the game draws it (a material on the <c>.shader_c</c>, which loads as an
	/// outdated shader and draws from its module, waited for) on a sphere and the ground, beside the same scene with the error
	/// shader: "draws" when the picture is neither that nor one flat colour.
	/// </summary>
	static void DrawModules( List<Row> rows, string folder )
	{
		var pictures = Path.Combine( folder, "drawn" );
		Directory.CreateDirectory( pictures );

		using var gpu = GpuDevice.Create( new DeviceOptions
		{
			ApplicationName = "Borealis Lab package shader modules",
			Validation = Args.Has( "-validation" ),
			Presentation = false,
			Message = m => { if ( m.Severity == MessageSeverity.Error ) Console.WriteLine( $"Borealis.Vulkan: {m.Severity} {m.Text}" ); },
		} );

		var attributes = new List<(string, float[])>();
		foreach ( var pair in (Args.String( "-package-attributes" ) ?? "").Split( ';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ) )
		{
			var (attribute, values) = (pair[..pair.IndexOf( '=' )], pair[(pair.IndexOf( '=' ) + 1)..].Split( ',' ).Select( v => float.Parse( v, System.Globalization.CultureInfo.InvariantCulture ) ).ToArray());
			attributes.Add( (attribute, values) );
		}

		var previous = RenderHost.Current;
		try
		{
			foreach ( var row in rows.Where( r => r.Today.StartsWith( "compiles", StringComparison.Ordinal ) || r.Today.StartsWith( "stand-in compiles", StringComparison.Ordinal ) ) )
			{
				if ( row.Kind == "compute" )
				{
					row.Drawn = "compute: nothing to draw";
					continue;
				}

				try
				{
					var name = $"{Regex.Replace( row.Name, "[^a-zA-Z0-9_]", "_" )}_{Hash( row.Path )}";
					var stage = Path.Combine( folder, "content", name );
					var relative = Path.GetRelativePath( row.Root, row.Path ).Replace( '\\', '/' );
					relative = Regex.Replace( relative, @"\.[0-9a-f]{12,16}\.shader_c$", ".shader_c" );
					Directory.CreateDirectory( Path.GetDirectoryName( Path.Combine( stage, relative ) ) );
					File.Copy( row.Path, Path.Combine( stage, relative ), true );

#pragma warning disable CA2000 // Disposed at the end of the iteration (the analyzer loses it through the render host)
					using var device = new BackendDevice( gpu );
#pragma warning restore CA2000
					device.Content.Add( stage );
					device.Passes.CompileInBackground = false;
					string error = null;
					device.Passes.Error = m => error ??= m;
					device.Shaders.Unloaded = m => error ??= m;
					RenderHost.Current = new BackendRenderHost( device );

					// A shader the engine has its own of by name (citizen_eye) draws as the engine's, not from the file
					if ( ((Borealis.GpuDevice)device).CreateMaterial( row.Name, Path.ChangeExtension( relative, ".shader" ) ) is not BackendMaterial material )
					{
						row.Drawn = "draws as the engine's own shader of that name";
						continue;
					}

					if ( material.Shader is null )
					{
						row.Drawn = "doesn't load: " + Flat( error ?? "" );
						continue;
					}

					var color = SurfaceParity.Rope( device ).Color;
					foreach ( var variable in material.Shader.Programs.Where( p => p is not null ).SelectMany( p => p.Variables ).Where( v => v.Name.StartsWith( "g_t", StringComparison.Ordinal ) ).Select( v => v.Name ).Distinct() )
						material.SetTexture( variable, (BackendTexture)device.LoadTexture( color ) );

					// -package-attributes "variable=x,y,z,w;...": values a game sets on the material (a spline's points, a shield's health)
					foreach ( var (variable, value) in attributes ) material.Set( variable, value );

					var errorShader = (BackendMaterial)((Borealis.GpuDevice)device).CreateMaterial( "error", ShaderLibrary.ErrorShader );
					var reference = SurfaceParity.Render( device, errorShader );

					// A UI shader draws as a panel's quad (Graphics.DrawQuad) and a post-processing one over the frame
					// (Graphics.Blit, the frame grabbed into its colour buffer), as the game draws them; anything else on meshes
					var module = row.ModulePath is { } modulePath && File.Exists( modulePath ) ? File.ReadAllText( modulePath ) : "";
					var how = UiShader( module ) ? "ui" : PostShader( module ) ? "post" : null;
					var drawn = how is null ? SurfaceParity.Render( device, material ) : DrawScreen( device, material, reference, how == "post", color );
					SurfaceParity.Save( drawn, Path.Combine( pictures, name + ".png" ) );
					var (mean, _, _, _) = SurfaceParity.Compare( drawn, how == "ui" ? Background( drawn.Length ) : reference );
					var flat = drawn.All( p => p.r == drawn[0].r && p.g == drawn[0].g && p.b == drawn[0].b );
					// One colour that isn't the clear colour (the reference's corner) is a draw that covers the frame: a quad in clip
					// space (portal_reference's mask), drawn on the meshes as everything else is
					var covers = flat && how is null && (drawn[0].r != reference[0].r || drawn[0].g != reference[0].g || drawn[0].b != reference[0].b);
					var result = covers ? "draws (covers the frame)" : flat ? "blank" : mean < 0.5 ? (how == "post" ? "leaves the frame as it was" : how == "ui" ? "blank" : "as the error shader") : "draws";
					row.Drawn = error is not null ? "error: " + Flat( error ) : how is null ? result : $"{result} ({how})";
					if ( result != "draws" ) row.Notes = (row.Notes.Length > 0 ? row.Notes + "; " : "") + "modes " + string.Join( ' ', material.Shader.Modes.Select( m => $"{m.Name}>{m.Fallback}[{string.Join( ',', m.Settings.Select( s => $"{s.Item1}={s.Item2}" ) )}]" ) );
				}
				catch ( Exception e )
				{
					row.Drawn = $"failed: {e.GetType().Name}: {Flat( e.Message )}";
				}

				Console.WriteLine( $"{row.Name}\tdrawn\t{row.Drawn}" );
			}
		}
		finally
		{
			gpu.WaitIdle();
			RenderHost.Current = previous;
		}
	}

	/// <summary>A shader of the UI's: its vertex stage is the panels'.</summary>
	static bool UiShader( string module ) => module.Contains( "#include \"ui/", StringComparison.Ordinal );

	/// <summary>
	/// A post-processing shader, drawn over the frame: its stages place no mesh in the world and it reads the frame's colour
	/// (or includes the post-processing headers).
	/// </summary>
	static bool PostShader( string module ) => module.Contains( "#include \"postprocess/", StringComparison.OrdinalIgnoreCase )
		|| Regex.IsMatch( module, @"Attribute\(\s*""ColorBuffer""|g_tColorBuffer" ) && !Regex.IsMatch( module, @"ProcessVertex|Position3WsToPs|Position3OsToPs" );

	const int ScreenWidth = 640, ScreenHeight = 400;
	static readonly Color32 ScreenBackground = new( 26, 31, 41, 255 );

	static Color32[] Background( int length ) => Enumerable.Repeat( ScreenBackground, length ).ToArray();

	/// <summary>A vertex as the engine's draws pass them (VertexStreamLayout.EngineVertex).</summary>
	[System.Runtime.InteropServices.StructLayout( System.Runtime.InteropServices.LayoutKind.Sequential )]
	readonly struct ScreenVertex( System.Numerics.Vector3 position, System.Numerics.Vector4 uv )
	{
		readonly System.Numerics.Vector3 position = position;
		readonly uint color = 0xFFFFFFFF;
		readonly System.Numerics.Vector3 normal = new( 0, 0, -1 );
		readonly System.Numerics.Vector4 uv0 = uv;
		readonly System.Numerics.Vector4 uv1;
		readonly System.Numerics.Vector4 tangent;
	}

	/// <summary>
	/// <paramref name="material"/> drawn as the game draws a screen shader: over <paramref name="frame"/> as
	/// <c>Graphics.Blit</c> does (<paramref name="post"/>, the frame in every texture the shader names by attribute, the
	/// material's own textures <paramref name="texture"/>), or as a panel's quad with <c>Graphics.DrawQuad</c> over a plain
	/// background, <paramref name="texture"/> its <c>Texture</c>.
	/// </summary>
	internal static Color32[] DrawScreen( BackendDevice device, BackendMaterial material, Color32[] frame, bool post, string texture )
	{
		// A draw whose pipeline is still being made is skipped: wait for it and draw again
		for ( int attempt = 0; ; attempt++ )
		{
			if ( DrawScreenOnce( device, material, frame, post, texture ) is { } drawn ) return drawn;
			if ( attempt >= 4 ) throw new InvalidOperationException( "the screen draw didn't draw (no mode or target for it, or its pipeline never came)" );
			SurfaceParity.WaitForPipelines( device );
		}
	}

	static Color32[] DrawScreenOnce( BackendDevice device, BackendMaterial material, Color32[] frame, bool post, string texture )
	{
		var gpu = device.Gpu;
		var rope = ((BackendTexture)device.LoadTexture( texture )).Handle;
		var pixels = new byte[frame.Length * 4];
		for ( int i = 0; i < frame.Length; i++ ) (pixels[i * 4], pixels[i * 4 + 1], pixels[i * 4 + 2], pixels[i * 4 + 3]) = (frame[i].r, frame[i].g, frame[i].b, 255);
		var frameTexture = gpu.CreateTexture( new TextureInfo { Width = ScreenWidth, Height = ScreenHeight, Depth = 1, Layers = 1, Mips = 1, Samples = 1, Dimension = TextureDimension.Texture2D, Format = Format.RGBA8Unorm, Usage = TextureUsage.Sampled | TextureUsage.CopyDestination, Name = "Package shader frame" } );
		gpu.WriteTexture( frameTexture, pixels );
		var readback = gpu.CreateBuffer( new BufferInfo { Size = ScreenWidth * ScreenHeight * 4, Memory = MemoryLocation.Readback, Name = "Package shader readback" } );

		using var drawer = new ShaderDrawer( device );
		var list = gpu.BeginCommandList( QueueType.Graphics, "Package shader screen draw" );
		var context = new GraphicsContext( gpu, drawer, list );
		var target = context.CreateTarget( ScreenWidth, ScreenHeight, Format.RGBA8Unorm, name: "Package shader screen" );
		context.SetTarget( target );
		context.Viewport = new System.Numerics.Vector4( 0, 0, ScreenWidth, ScreenHeight );
		context.Clear( new System.Numerics.Vector4( ScreenBackground.r / 255f, ScreenBackground.g / 255f, ScreenBackground.b / 255f, 1 ) );

		var attributes = new ShaderAttributes();
		foreach ( var variable in material.Shader.Programs.Where( p => p is not null ).SelectMany( p => p.Variables ).Where( v => v.Type is VariableType.Texture2D ) )
		{
			var attributed = !string.IsNullOrEmpty( variable.Attribute );
			var bound = post && (attributed || variable.Name.Contains( "Color", StringComparison.OrdinalIgnoreCase ) && !variable.Name.StartsWith( "g_tColor", StringComparison.Ordinal )) ? frameTexture : rope;
			attributes.Set( variable.Name, bound );
			if ( attributed ) attributes.Set( variable.Attribute, bound );
		}

		attributes.Set( "Texture", post ? frameTexture : rope );

		// The view's constants, as a camera's frame binds them for the draws it runs (viewport size, time)
		var view = new RenderView { Time = 12.5f, FieldOfView = 60, ZNear = 4, ZFar = 3000, Viewport = new Rect( 0, 0, ScreenWidth, ScreenHeight ), Position = new Vector3( -330, 80, 200 ) };
		view.Rotation = Rotation.LookAt( new Vector3( 0, 0, 30 ) - view.Position );
		var constants = new ViewConstants();
		view.FillConstants( ref constants, new Vector2( ScreenWidth, ScreenHeight ), 12.5f );
		attributes.SetData( "PerViewConstantBuffer_t", System.Runtime.InteropServices.MemoryMarshal.AsBytes( new ReadOnlySpan<ViewConstants>( ref constants ) ).ToArray() );
		attributes.Set( "LayerMat", ShaderDefaults.Floats( System.Numerics.Matrix4x4.Identity ) );
		attributes.Set( "TransformMat", ShaderDefaults.Floats( System.Numerics.Matrix4x4.Identity ) );
		attributes.Set( "PainterScissorIndex", -1 );

		bool drew;
		if ( post )
		{
			// Graphics.Blit's quad: clip space, uvs from the top left
			ReadOnlySpan<ScreenVertex> quad =
			[
				new( new( -1, -1, 0.5f ), new( 0, 1, 0, 0 ) ),
				new( new( 1, -1, 0.5f ), new( 1, 1, 1, 0 ) ),
				new( new( -1, 1, 0.5f ), new( 0, 0, 0, 1 ) ),
				new( new( 1, 1, 0.5f ), new( 1, 0, 1, 1 ) ),
			];
			drew = context.DrawVertices( material.Shader, attributes, System.Runtime.InteropServices.MemoryMarshal.AsBytes( quad ), VertexStreamLayout.EngineVertex, 4, PrimitiveTopology.TriangleStrip );
		}
		else
		{
			var rect = new System.Numerics.Vector4( 120, 60, 400, 280 );
			attributes.Set( "BoxPosition", rect.X, rect.Y );
			attributes.Set( "BoxSize", rect.Z, rect.W );
			drew = context.DrawQuad( material.Shader, attributes, rect, 0xFFFFFFFF );
		}

		context.CopyToBuffer( target, readback );
		gpu.Wait( gpu.Submit( context.List ) );
		var read = gpu.Map( readback ).ToArray();
		context.Release();
		gpu.Destroy( readback );
		gpu.Destroy( frameTexture );
		if ( !drew ) return null;

		var result = new Color32[frame.Length];
		for ( int i = 0; i < result.Length; i++ ) result[i] = new Color32( read[i * 4], read[i * 4 + 1], read[i * 4 + 2], 255 );
		return result;
	}

	static string Hash( string text ) => System.Convert.ToHexString( System.Security.Cryptography.SHA256.HashData( System.Text.Encoding.UTF8.GetBytes( text ) ), 0, 3 ).ToLowerInvariant();

	static string FirstError( string errors ) => Flat( errors.Split( '\n' ).FirstOrDefault( l => l.Contains( "error", StringComparison.OrdinalIgnoreCase ) ) ?? errors.Split( '\n' ).FirstOrDefault( l => l.Trim().Length > 0 ) ?? "" );

	static string Flat( string text ) => text.Replace( '\t', ' ' ).Replace( "\r", "" ).Replace( '\n', ' ' ).Trim();
}
