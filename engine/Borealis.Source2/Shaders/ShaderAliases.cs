namespace Borealis.Source2.Shaders;

/// <summary>
/// Resolves engine shader aliases and legacy paths for material compilation, editing and rendering.
/// </summary>
public static class ShaderAliases
{
	/// <summary>A shader's name (no folder or extension) to the name of the shader it stands for.</summary>
	public static IReadOnlyDictionary<string, string> Names { get; } = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase )
	{
		["complex"] = "standard",
		["simple"] = "standard",
		["generic"] = "standard",
	};

	/// <summary>
	/// Maps legacy paths relative to <c>shaders/</c> to their current paths, without extensions.
	/// <see cref="ResolveMoved"/> warns once per mapped shader.
	/// </summary>
	public static IReadOnlyDictionary<string, string> Moved => moved;

	static readonly Dictionary<string, string> moved = new( StringComparer.OrdinalIgnoreCase )
	{
		// GPU-driven culling, visibility ids and shadow tiles
		["borealis_gpu_driven_compact_cs"] = "passes/gpu_driven/borealis_gpu_driven_compact_cs",
		["borealis_gpu_driven_cull_cs"] = "passes/gpu_driven/borealis_gpu_driven_cull_cs",
		["borealis_gpu_driven_figure"] = "passes/gpu_driven/borealis_gpu_driven_figure",
		["borealis_gpu_driven_ids"] = "passes/gpu_driven/borealis_gpu_driven_ids",
		["borealis_gpu_driven_mark_cs"] = "passes/gpu_driven/borealis_gpu_driven_mark_cs",
		["borealis_hiz_cs"] = "passes/gpu_driven/borealis_hiz_cs",
		["borealis_ids_normals_cs"] = "passes/gpu_driven/borealis_ids_normals_cs",
		["borealis_ids_view_cs"] = "passes/gpu_driven/borealis_ids_view_cs",
		["borealis_instance_cull_cs"] = "passes/gpu_driven/borealis_instance_cull_cs",
		["borealis_meshlet_cull_cs"] = "passes/gpu_driven/borealis_meshlet_cull_cs",
		["borealis_meshlet_ids"] = "passes/gpu_driven/borealis_meshlet_ids",
		["borealis_resident_cull_cs"] = "passes/gpu_driven/borealis_resident_cull_cs",
		["borealis_shadow_cache_copy"] = "passes/gpu_driven/borealis_shadow_cache_copy",
		["borealis_shadow_receivers_cs"] = "passes/gpu_driven/borealis_shadow_receivers_cs",
		["borealis_shadow_tiles_cs"] = "passes/gpu_driven/borealis_shadow_tiles_cs",

		// Lighting
		["clustered_light_culling_cs"] = "passes/lighting/clustered_light_culling_cs",
		["cs_volumetric_fog"] = "passes/lighting/cs_volumetric_fog",
		["envmap_filtering_cs"] = "passes/lighting/envmap_filtering_cs",
		["gtao_cs"] = "passes/lighting/gtao_cs",
		["lightmap_bake_cs"] = "passes/lighting/lightmap_bake_cs",
		["particle_lighting_cs"] = "passes/lighting/particle_lighting_cs",
		["screen_space_reflections_classify_cs"] = "passes/lighting/screen_space_reflections_classify_cs",
		["screen_space_reflections_cs"] = "passes/lighting/screen_space_reflections_cs",
		["screen_space_shadows_cs"] = "passes/lighting/screen_space_shadows_cs",

		// The frame's copies, resolves, downsamples, upscales and compute work
		["clutter_cull_cs"] = "passes/frame/clutter_cull_cs",
		["copytexture"] = "passes/frame/copytexture",
		["cs_compress_dxt5"] = "passes/frame/cs_compress_dxt5",
		["depthaware_mask_cs"] = "passes/frame/depthaware_mask_cs",
		["depthresolve"] = "passes/frame/depthresolve",
		["depthresolve_cs"] = "passes/frame/depthresolve_cs",
		["downsample_cs"] = "passes/frame/downsample_cs",
		["downsample_depth"] = "passes/frame/downsample_depth",
		["downsample_spd"] = "passes/frame/downsample_spd",
		["framecopy_mask_cs"] = "passes/frame/framecopy_mask_cs",
		["framecopy_mips_cs"] = "passes/frame/framecopy_mips_cs",
		["framecopy_tail_cs"] = "passes/frame/framecopy_tail_cs",
		["fsr1_easu"] = "passes/frame/fsr1_easu",
		["fsr1_rcas"] = "passes/frame/fsr1_rcas",
		["line_cs"] = "passes/frame/line_cs",
		["morph_composite"] = "passes/frame/morph_composite",
		["motion_vectors"] = "passes/frame/motion_vectors",
		["occlusion_cull_cs"] = "passes/frame/occlusion_cull_cs",
		["reactive_mask_generate"] = "passes/frame/reactive_mask_generate",
		["skinning_cs"] = "passes/frame/skinning_cs",
		["sort_cs"] = "passes/frame/sort_cs",
		["text_gpufont_cs"] = "passes/frame/text_gpufont_cs",
		["tonemap_query"] = "passes/frame/tonemap_query",
		["yuv_resolve_cs"] = "passes/frame/yuv_resolve_cs",

		// Editor and tool overlays, gizmos and debug views. tools_wireframe and tools_shading_complexity stay at the top, as
		// depth_only does: shaders name them by bare file name as their modes' fallbacks
		["tools_2d_generic"] = "tools/tools_2d_generic",
		["tools_generic"] = "tools/tools_generic",
		["tools_light_probe"] = "tools/tools_light_probe",
		["tools_selection_mask"] = "tools/tools_selection_mask",
		["tools_selection_outline"] = "tools/tools_selection_outline",
		["tools_selection_overlay"] = "tools/tools_selection_overlay",
		["tools_selection_stencil_copy"] = "tools/tools_selection_stencil_copy",
		["tools_solid"] = "tools/tools_solid",
		["tools_sprite"] = "tools/tools_sprite",
		["tools_textured_unlit"] = "tools/tools_textured_unlit",
		["tools_view"] = "tools/tools_view",
		["tools_visualize_collision_mesh"] = "tools/tools_visualize_collision_mesh",
		["tools_visualize_tangent_frame"] = "tools/tools_visualize_tangent_frame",
		["terrain_brush"] = "tools/terrain_brush",
		["visualize_quad_overdraw"] = "tools/visualize_quad_overdraw",
		["gizmo/gizmo_grid"] = "tools/gizmo/gizmo_grid",
		["gizmo/gizmo_line"] = "tools/gizmo/gizmo_line",
		["gizmo/gizmo_sprite"] = "tools/gizmo/gizmo_sprite",
		["Debug/screen_texture"] = "tools/debug/screen_texture",
		["debug_shadow_map"] = "tools/debug/debug_shadow_map",
		["debug_show_texture"] = "tools/debug/debug_show_texture",
		["debug_wireframe_2d"] = "tools/debug/debug_wireframe_2d",
		["debugoverlay_wireframe"] = "tools/debug/debugoverlay_wireframe",
		["lpv_debug"] = "tools/debug/lpv_debug",
		["motion_vectors_debug"] = "tools/debug/motion_vectors_debug",
		["occlusion_debug_cs"] = "tools/debug/occlusion_debug_cs",
		["reactive_mask_debug"] = "tools/debug/reactive_mask_debug",

		// MovieMaker's export
		["moviemaker_accumulate_cs"] = "moviemaker/moviemaker_accumulate_cs",
		["moviemaker_alphadivide_cs"] = "moviemaker/moviemaker_alphadivide_cs",

		// The scene renderer's test shaders
		["scene_renderer_attribute_test"] = "tests/scene_renderer_attribute_test",
		["scene_renderer_depth_chain"] = "tests/scene_renderer_depth_chain",
		["scene_renderer_mesh"] = "tests/scene_renderer_mesh",

		// The UI's shaders and the HUD's lines
		["ui"] = "ui/ui",
		["ui_backdropfilter"] = "ui/ui_backdropfilter",
		["ui_basic"] = "ui/ui_basic",
		["ui_borderwrap"] = "ui/ui_borderwrap",
		["ui_cssbox"] = "ui/ui_cssbox",
		["ui_cssbox_batched"] = "ui/ui_cssbox_batched",
		["ui_dropshadow"] = "ui/ui_dropshadow",
		["ui_filter"] = "ui/ui_filter",
		["ui_text"] = "ui/ui_text",
		["Hud/line"] = "ui/hud/line",

		// DDGI's probe updates, from common/
		["common/DDGI/ddgi_depth_copy_cs"] = "passes/lighting/ddgi/ddgi_depth_copy_cs",
		["common/DDGI/ddgi_integrate_cs"] = "passes/lighting/ddgi/ddgi_integrate_cs",
	};

	/// <summary>
	/// Receives the first legacy-path warning for each shader. Defaults to standard error until the host installs a logger.
	/// </summary>
	public static Action<string> Warn { get; set; } = message => Console.Error.WriteLine( message );

	static readonly HashSet<string> warned = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Return the mapped path for a moved shader. Otherwise, replace a known alias in a bare name or a <c>shaders</c> folder,
	/// preserving the folder and extension.
	/// </summary>
	public static string Resolve( string shader )
	{
		var moved = ResolveMoved( shader );
		if ( !ReferenceEquals( moved, shader ) ) return moved;

		if ( Split( shader ) is not var (folder, name, rest) ) return shader;
		return Names.TryGetValue( name, out var standsFor ) ? folder + standsFor + rest : shader;
	}

	static readonly Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> movedBySpan = moved.GetAlternateLookup<ReadOnlySpan<char>>();

	/// <summary>
	/// Resolve a legacy shader path, adding <c>shaders/</c> for relative names, and warn once per mapped shader.
	/// Unmapped names retain the original string instance.
	/// </summary>
	public static string ResolveMoved( string shader )
	{
		if ( string.IsNullOrEmpty( shader ) ) return shader;

		// The path under its shaders folder (all of it without one), up to the extension
		var path = shader.AsSpan();
		var start = UnderShaders( path );
		var relative = path[start..];
		var slash = relative.LastIndexOfAny( '/', '\\' );
		var dot = relative[(slash + 1)..].IndexOf( '.' );
		var stem = dot < 0 ? relative : relative[..(slash + 1 + dot)];

		string target;
		if ( stem.Contains( '\\' ) )
		{
			if ( !moved.TryGetValue( stem.ToString().Replace( '\\', '/' ), out target ) ) return shader;
		}
		else if ( !movedBySpan.TryGetValue( stem, out target ) ) return shader;

		var rest = relative[stem.Length..];
		var resolved = start > 0 ? string.Concat( path[..start], target, rest ) : string.Concat( "shaders/", target, rest.IsEmpty ? ".shader".AsSpan() : rest );

		bool first;
		lock ( warned ) first = warned.Add( target );
		if ( first ) Warn?.Invoke( $"Shader '{shader}' has moved to '{resolved}': name it by its new path. The old one keeps working." );
		return resolved;
	}

	/// <summary>Where the part of a path under its last <c>shaders</c> folder starts; 0 when it has none.</summary>
	static int UnderShaders( ReadOnlySpan<char> path )
	{
		const string Folder = "shaders";
		for ( int i = path.Length - Folder.Length - 1; i >= 0; i-- )
		{
			if ( (i == 0 || path[i - 1] is '/' or '\\') && path[i + Folder.Length] is '/' or '\\' && path.Slice( i, Folder.Length ).Equals( Folder, StringComparison.OrdinalIgnoreCase ) )
				return i + Folder.Length + 1;
		}

		return 0;
	}

	/// <summary>
	/// A shader named bare or in a <c>shaders</c> folder, split into the folder (with its slash, empty when bare), the name
	/// and what follows it (its extension); null for one in any other folder.
	/// </summary>
	static (string Folder, string Name, string Extension)? Split( string shader )
	{
		if ( string.IsNullOrEmpty( shader ) ) return null;

		var slash = shader.LastIndexOfAny( ['/', '\\'] );
		var folder = shader[..(slash + 1)];
		if ( folder.Length > 0 && !folder.TrimEnd( '/', '\\' ).Replace( '\\', '/' ).Split( '/' )[^1].Equals( "shaders", StringComparison.OrdinalIgnoreCase ) ) return null;

		var file = shader[(slash + 1)..];
		var dot = file.IndexOf( '.' );
		var name = dot < 0 ? file : file[..dot];
		return (folder, name, file[name.Length..]);
	}
}
