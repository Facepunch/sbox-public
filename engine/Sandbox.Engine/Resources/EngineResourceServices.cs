using Sandbox.Engine;
using Sandbox.Resources;
using System.Reflection;
using System.Text.Json;
using System.Runtime.CompilerServices;

namespace Sandbox;

[SkipHotload]
internal static class EngineResourceServices
{
	[System.Diagnostics.CodeAnalysis.SuppressMessage( "Usage", "CA2255", Justification = "Installs engine implementations before the independent service tiers are used by game or editor code." )]
	[ModuleInitializer]
	internal static void Initialize()
	{
		ResourceServices.RegisterWeak = static resource => MainThread.Queue( () => Game.Resources?.RegisterWeak( resource ) );
		ResourceServices.Unregister = static resource => MainThread.Queue( () => Game.Resources?.Unregister( resource ) );
		ResourceServices.QueueDispose = MainThread.QueueDispose;
		EngineTextureServices.Initialize();
		EngineMaterialServices.Initialize();
		ShaderServices.ReadSchema = EngineShaderServices.ReadSchema;
		ShaderServices.IsDedicatedServer = static () => Application.IsDedicatedServer;
		ShaderServices.FindResource = static ( ref ResourceId id ) => Game.Resources.TryGetNative<Shader>( ref id, out var shader ) ? shader : null;
		ShaderServices.Content = static () => Graphics.BorealisVulkanContent;
		ShaderServices.FileSystem = static () => FileSystem.Mounted;
		if ( Application.IsStandalonePanelBuild ) return;
		ShaderServices.CompileAnonymous = Engine.Shaders.GameShaders.CompileAnonymous;
		ShaderServices.CompileSource = Engine.Shaders.GameShaders.CompileSource;
		ShaderServices.CompileFile = Engine.Shaders.GameShaders.Compile;
		ResourceServices.LoadNative = LoadNative;
		ResourceServices.Load = Load;
		ResourceServices.ReadJson = LoadJsonReference;
		ResourceServices.WriteJson = WriteJsonReference;
		ResourceServices.ReadById = ReadById;
		ResourceServices.Reloaded = OnResourceReloaded;
		ResourceServices.Loaded = OnResourceLoaded;
		ResourceServices.GuidChanged = OnGuidChanged;
		ResourceServices.PathChanged = OnResourcePathChanged;
		ResourceServices.ResolvesByGuid = static () => Application.IsEditor;
		// Only the editor captures a path's GUID for references it writes; elsewhere references keep what content carried
		ResourceServices.PathToGuid = static path => Application.IsEditor && !string.IsNullOrEmpty( path ) && NativeEngine.g_pResourceSystem.ResolvePathToGuid( path, out var guid ) ? guid : null;
		ResourceServices.PackagePath = NativeEngine.g_pResourceSystem.ResolvePackagePath;
		ResourceServices.GuidToPath = static guid => Application.IsEditor
			? NativeEngine.g_pResourceSystem.ResolveGuidToPath( guid )
			: Game.Resources?.Get<Resource>( guid )?.ResourcePath;
		ResourceServices.ReadBlock = NativeEngine.EngineGlue.ReadCompiledResourceFileBlock;
		ResourceServices.JsonOptions = static () => Json.options;
		ResourceServices.AssetIcon = CreateAssetTypeIcon;
		ResourceServices.SimpleIcon = CreateSimpleAssetTypeIcon;
	}
	internal static Resource LoadNative( Type t, ResourceId id )
	{
		if ( t == typeof( Material ) ) return Material.Load( id );
		if ( t == typeof( Texture ) ) return Texture.Load( id );
		if ( t == typeof( Model ) ) return Model.Load( id );
		if ( t == typeof( SoundFile ) ) return SoundFile.Load( id.Path ); // todo: guid me
#pragma warning disable CS0618
		if ( t == typeof( AnimationGraph ) ) return AnimationGraph.Load( id );
#pragma warning restore CS0618
		if ( t == typeof( Animation.Graph ) ) return Animation.Graph.Load( id );
		if ( t == typeof( Animation.Clip ) ) return Animation.Clip.Load( id );
		if ( t == typeof( Animation.Skeleton ) ) return Animation.Skeleton.Load( id );
		if ( t == typeof( Shader ) ) return Shader.Load( id );
		if ( t == typeof( PhysicsGroupDescription ) ) return PhysicsGroupDescription.Load( id );

		return null;
	}

	internal static void OnResourceReloaded( string resourceName, IntPtr nativePointer )
	{
		Log.Trace( $"Resource Reloaded: '{resourceName}'" );

		if ( NativeResourceCache.TryGetValue( nativePointer.ToInt64(), out Resource resource ) )
		{
			var library = Engine.GlobalContext.Game.ResourceSystem ?? Engine.GlobalContext.Menu.ResourceSystem;

			library.MoveResource( resource, resourceName );

			Log.Trace( $" - '{resource}'" );
			if ( resource is null ) return;

			resource.NotifyReloaded();
		}
	}

	internal static void OnResourceLoaded( string resourceName, IntPtr header, ulong dataSize )
	{
		if ( dataSize > int.MaxValue )
		{
			Log.Warning( $"Cannot read managed resource blocks from '{resourceName}': loaded data exceeds the supported size." );
			return;
		}

		// This fires from the engine frame, outside any context scope - the wrapper
		// could be registered in either context's resource system, so check both.
		// Native loads can also finish after these systems have been cleared during shutdown.
		var resource = Engine.GlobalContext.Game.ResourceSystem?.Get( typeof( Resource ), resourceName )
			?? Engine.GlobalContext.Menu.ResourceSystem?.Get( typeof( Resource ), resourceName );

		resource?.OnLoaded( new ResourceLoadContext( resourceName, header, (int)dataSize ) );
	}

	internal static void OnGuidChanged( string resourceName, Guid guid )
	{
		var version = GuidChangeVersions.AddOrUpdate( resourceName, 1, ( _, v ) => v + 1 );

		// The startup scan runs on a worker thread, and the resource system isn't thread-safe
		if ( !ThreadSafe.IsMainThread )
		{
			// By the time this runs a newer change for the same resource may have been applied
			MainThread.Queue( () =>
			{
				if ( GuidChangeVersions.TryGetValue( resourceName, out var latest ) && latest == version )
					ApplyGuidChange( resourceName, guid );
			} );
			return;
		}

		ApplyGuidChange( resourceName, guid );
	}

	internal static void OnResourcePathChanged( Guid guid, string newPath )
	{
		// not guaranteed to fire on the main thread - defer the actual index mutation, and
		// re-resolve the resource at that point rather than capturing it now, so this can't
		// race a more recent rename/unregister that happens before this runs.
		MainThread.Queue( () =>
		{
			var lib = Engine.GlobalContext.Game.ResourceSystem ?? Engine.GlobalContext.Menu.ResourceSystem;
			if ( lib.Get<Resource>( guid ) is { } resource )
			{
				lib.MoveResource( resource, newPath );
			}
		} );
	}

	static void ApplyGuidChange( string resourceName, Guid guid )
	{
		// This fires from the engine frame, outside any context scope - the wrapper
		// could be registered in either context's resource system, so check both.
		var lib = Engine.GlobalContext.Game.ResourceSystem ?? Engine.GlobalContext.Menu.ResourceSystem;

		var resource = lib.Get( typeof( Resource ), resourceName );
		if ( resource.IsValid() )
		{
			lib.AssignGuid( resource, guid );
		}
	}

	static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> GuidChangeVersions = new();

	internal static Resource ReadById( ulong id, Type targetType )
	{
		var resource = Game.Resources.GetByIdLong<Resource>( id );
		if ( resource is not null ) return resource;
		var path = Game.Resources.LookupPath( id );
		return path is null ? null : Resource.Load( targetType, path );
	}

	internal static Resource Load( Type targetType, ResourceId id )
	{
		if ( Game.Resources.TryLoadUncompiledResource( targetType, id, FileSystem.Mounted, out var uncompiled ) )
		{
			return uncompiled;
		}

		if ( targetType.IsAssignableTo( typeof( GameResource ) ) )
		{
			if ( !string.IsNullOrEmpty( id.Path ) )
			{
				string path = id.Path;
				if ( !path.EndsWith( "_c" ) ) path += "_c";

				// at this point the type may be a common base class
				// but we want to make sure we're loading this resource as the type it ACTUALLY is
				var extension = System.IO.Path.GetExtension( path );
				if ( Game.Resources.TryGetType( extension, out var resourceAttribute ) )
				{
					targetType = resourceAttribute.TargetType;
				}
			}

			// GameResource: Fetch it from the cache, or setup a deferred load
			return GameResource.GetPromise( targetType, id );
		}

		// For native resource types, use direct loading
		return LoadNative( targetType, id );
	}

	internal static Resource LoadJsonReference( Type targetType, ref Utf8JsonReader reader )
	{
		if ( reader.TokenType == JsonTokenType.String )
		{
			// legacy: just a path
			return Load( targetType, reader.GetString() );
		}

		using var doc = JsonDocument.ParseValue( ref reader );
		var root = doc.RootElement;

		if ( root.ValueKind != JsonValueKind.Object )
			return default;

		//
		// Embedded resource
		//
		if ( root.TryGetProperty( "$compiler", out var _ ) )
		{
			EmbeddedResource serializedResource;
			try
			{
				serializedResource = root.Deserialize<EmbeddedResource>();
			}
			catch ( System.Exception e )
			{
				Log.Warning( e, $"Couldn't deserialize embedded resource data for {targetType.Name}" );
				return default;
			}

			//
			// If there's a compiled version then use it, but store the generation data too
			//
			if ( !string.IsNullOrWhiteSpace( serializedResource.CompiledPath ) )
			{
				var resource = Load( targetType, serializedResource.CompiledPath );

				// Store embedded resource data if the resource supports it
				if ( resource is not null )
				{
					resource.EmbeddedResource = serializedResource;
				}

				return resource;
			}

			//
			// This is an embedded type, it's edited inline wherever it is
			// We could make this applicable for Resources too surely, the only thing stopping us is PushDeserializationScope
			//
			if ( targetType.IsAssignableTo( typeof( GameResource ) ) && serializedResource.ResourceCompiler == "embed" )
			{
				//
				// Inherited resource
				//
				if ( !string.IsNullOrEmpty( serializedResource.TypeName ) )
				{
					var type = GlobalContext.Current.TypeLibrary.GetType( serializedResource.TypeName );
					if ( type is not null && type.TargetType.IsAssignableTo( targetType ) )
					{
						targetType = type.TargetType;
					}
				}

				// Prefabs and scenes load their scripts as trusted files later, so they only come from disk
				if ( targetType.GetCustomAttribute<AssetTypeAttribute>()?.Flags.HasFlag( AssetTypeFlags.NoEmbedding ) == true )
				{
					Log.Warning( $"{targetType.Name} can't be embedded" );
					return default;
				}

				var resource = System.Activator.CreateInstance( targetType ) as GameResource;
				if ( resource is not null )
				{
					resource.DeserializeEmbedded( serializedResource.Data );
					resource.EmbeddedResource = serializedResource;

					return resource;
				}
			}

			var options = ResourceGenerator.Options.Default;
			return ResourceGenerator.CreateResource( serializedResource, options, targetType );
		}

		//
		// Resource reference, either by path or by guid
		//

		Guid? guid = null;
		if ( root.TryGetProperty( "Id", out var idElement ) && idElement.TryGetGuid( out var id ) && id != default )
		{
			guid = id;
		}

		string path = null;
		if ( root.TryGetProperty( "Path", out var pathElement ) )
		{
			path = pathElement.GetString();
		}

		return Load( targetType, new ResourceId { Guid = guid, Path = path } );
	}

	internal static void WriteJsonReference( Resource resource, Utf8JsonWriter writer )
	{
		// if we have an embedded resource, write that instead of the id
		if ( resource.EmbeddedResource.HasValue )
		{
			//
			// This is an embedded resource, so we want to store all the data inline
			//
			if ( resource.EmbeddedResource.Value is var embedded && embedded.ResourceCompiler == "embed" )
			{
				resource.EmbeddedResource = embedded with { Data = Json.SerializeAsObject( resource ) };
			}

			JsonSerializer.Serialize( writer, resource.EmbeddedResource );
			return;
		}

		if ( resource.Guid == default )
		{
			// no known guid, just write the path
			writer.WriteStringValue( resource.ResourcePath );
			return;
		}

		writer.WriteStartObject();
		writer.WriteString( "Id", resource.Guid );
		writer.WriteString( "Path", resource.ResourcePath );
		// might be a good idea to store type?
		writer.WriteEndObject();
	}

	internal static Bitmap CreateAssetTypeIcon( Resource resource, int width, int height )
	{
		// backwards compatibility
#pragma warning disable CS0618
		var gr = GlobalContext.Current.TypeLibrary.GetAttribute<GameResourceAttribute>( resource.GetType() );

		var icon = gr?.Icon ?? "question_mark";
		Color fg = gr?.IconFgColor ?? "#1a2c17";
		Color bg = gr?.IconBgColor ?? "#67ac5c";

		if ( string.IsNullOrEmpty( icon ) ) icon = "question_mark";

		// we're not supporting loading from paths anymore. I don't think we ever did?
		if ( icon.Contains( "/" ) || icon.Contains( "\\" ) ) icon = "question_mark";

		return CreateSimpleAssetTypeIcon( icon, width, height, bg, fg );
#pragma warning restore CS0618
	}

	internal static Bitmap CreateSimpleAssetTypeIcon( string icon, int width, int height, Color? background, Color? foreground )
	{
		Color fg = foreground ?? "#1a2c17";
		Color bg = background ?? "#67ac5c";

		var bitmap = new Bitmap( width, height );
		bitmap.Clear( new Color( 0, 0, 0, 0 ) );

		bitmap.SetRadialGradient( width * 0.1f, height * 2, Gradient.FromColors( bg, bg.Darken( 0.25f ) ) );
		bitmap.DrawRoundRect( bitmap.Rect, 4 );

		bitmap.DrawText( new TextRendering.Scope( icon, fg, height * 0.8f, "Material Symbols Outlined" ), bitmap.Rect, TextFlag.Center | TextFlag.DontClip );
		return bitmap;
	}
}
