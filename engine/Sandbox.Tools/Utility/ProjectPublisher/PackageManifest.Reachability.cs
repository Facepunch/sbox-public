using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Sandbox.DataModel;
using Project = Sandbox.Project;
using System;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace Editor;

public partial class ProjectPublisher
{
	public partial class PackageManifest
	{
		async Task<List<Asset>> FindAssetsToPublish( Project project, List<Asset> assets, CancellationToken cancel )
		{
			// Existing projects keep publishing all assets until they opt in.
			if ( !publishingOptions.PublishUsedAssetsOnly ) return assets;

			progress?.SetProgressMessage( "Finding publish roots.." );
			var configuredPaths = ScenePaths( project ).Where( IsReferencePath ).ToList();
			foreach ( var file in Assets.Where( x => x.Name.StartsWith( "ProjectSettings/", StringComparison.OrdinalIgnoreCase )
				&& (x.Name.EndsWith( ".config", StringComparison.OrdinalIgnoreCase ) || x.Name.EndsWith( ".json", StringComparison.OrdinalIgnoreCase )) ) )
			{
				configuredPaths.AddRange( GetSettingsPaths( file ) );
			}

			configuredPublishPaths.UnionWith( configuredPaths.Select( ResourceRule.NormalizePath ) );
			var roots = FindPublishRoots( assets, AssetPaths, configuredPaths, publishingOptions.Resources );
			// A configured scene can also belong to an installed package outside the project's asset directories.
			foreach ( var path in configuredPaths )
			{
				if ( AssetSystem.FindByPath( path ) is { } asset ) roots.Add( asset );
			}

			var used = await FindReachableAssets( roots, async asset =>
			{
				await YieldPreview( cancel );
				// Compile before reading references so edited or newly created assets have an up-to-date graph.
				if ( !IsShippedContent( shippedContentRoot, asset.AbsolutePath ) )
					await asset.CompileIfNeededAsync();
				return asset.GetReferences( false );
			}, cancel );

			foreach ( var path in configuredPaths )
				await IncludeLooseReference( path );

			// GameResource JSON records raw image paths as compile inputs. Preserve those runtime files,
			// without publishing the source textures/meshes used to compile native materials and models.
			foreach ( var asset in used.Where( x => x.AssetType.IsGameResource ).ToArray() )
			{
				cancel.ThrowIfCancellationRequested();
				foreach ( var path in asset.GetInputDependencies() )
				{
					if ( AssetSystem.FindByPath( path ) is { } image && image.AssetType == AssetType.ImageFile )
					{
						used.Add( image );
						await IncludeLooseReference( path );
					}
				}
			}

			foreach ( var script in FindReferencedScriptAssets( used, assets, cancel ) )
			{
				cancel.ThrowIfCancellationRequested();
				used.Add( script );
			}

			var omitted = assets.Where( x => !used.Contains( x ) ).ToList();
			if ( omitted.Count > 0 )
			{
				var names = string.Join( ", ", omitted.Take( 20 ).Select( x => x.Path ) );
				if ( omitted.Count > 20 ) names += $", and {omitted.Count - 20} more";
				Log.Info( $"Leaving out {omitted.Count} assets outside the publish roots and their dependencies: {names}. Put assets loaded from code in Resources or list them under Resource Files." );
			}

			// Collect sidecar game files (such as navdata) for dependencies as well as roots.
			return used.ToList();
		}

		static IEnumerable<string> AssetPaths( Asset asset ) => [asset.Path, asset.RelativePath, asset.GetSourceFile(), asset.GetCompiledFile()];

		/// <summary>
		/// Only a game starts from scenes. An addon's scene settings could name a scene of the game it targets.
		/// </summary>
		static IEnumerable<string> ScenePaths( Project project ) => project.Config.Type == "game" ? GetConfiguredScenePaths( project.Config ) : [];

		internal static IEnumerable<string> GetConfiguredScenePaths( ProjectConfig config )
		{
			yield return config.GetMetaOrDefault( "StartupScene", "start.scene" );
			yield return config.GetMetaOrDefault( "MapStartupScene", "" );
			yield return config.GetMetaOrDefault( "DedicatedServerStartupScene", "" );
			yield return config.GetMetaOrDefault( "SystemScene", "" );
			yield return config.GetMetaOrDefault( "MenuScene", "" );
			yield return config.GetMetaOrDefault( "LoadingScene", "" );
		}

		internal IEnumerable<string> GetSettingsPaths( ProjectFile file )
		{
			try
			{
				var text = file.Contents is not null ? System.Text.Encoding.UTF8.GetString( file.Contents ) : File.ReadAllText( file.AbsolutePath );
				return GetSettingsPaths( text );
			}
			catch ( Exception exception ) when ( exception is JsonException or IOException or UnauthorizedAccessException )
			{
				Errors.Add( $"Cannot read resource references from {file.Name}: {exception.Message}" );
				return [];
			}
		}

		/// <summary>
		/// Project settings contain serialized resource/file references. Only complete paths are considered;
		/// property names, wildcards and code are never interpreted as references.
		/// </summary>
		internal static IEnumerable<string> GetSettingsPaths( string json )
		{
			using var document = JsonDocument.Parse( json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip } );
			return Strings( document.RootElement ).Where( IsReferencePath ).ToArray();

			static IEnumerable<string> Strings( JsonElement element )
			{
				if ( element.ValueKind == JsonValueKind.String ) yield return element.GetString();
				else if ( element.ValueKind == JsonValueKind.Object )
				{
					foreach ( var property in element.EnumerateObject() )
						foreach ( var value in Strings( property.Value ) ) yield return value;
				}
				else if ( element.ValueKind == JsonValueKind.Array )
				{
					foreach ( var item in element.EnumerateArray() )
						foreach ( var value in Strings( item ) ) yield return value;
				}
			}
		}

		internal static HashSet<T> FindPublishRoots<T>( IEnumerable<T> assets, Func<T, IEnumerable<string>> pathsOf,
			IEnumerable<string> configuredPaths, string resourcePatterns )
		{
			var configured = configuredPaths.Where( IsReferencePath ).Select( ResourceRule.NormalizePath ).ToHashSet( StringComparer.OrdinalIgnoreCase );
			var patterns = new ResourceRuleMatcher( resourcePatterns );
			return assets.Where( asset =>
			{
				var paths = pathsOf( asset ).Where( x => !string.IsNullOrWhiteSpace( x ) ).Select( ResourceRule.NormalizePath ).ToArray();
				// Rules apply to the asset as a whole, across source and compiled aliases.
				return paths.Any( path => IsResourcesPath( path ) || configured.Contains( path ) ) || patterns.Matches( paths );
			} ).ToHashSet();
		}

		internal static async Task<HashSet<T>> FindReachableAssets<T>( IEnumerable<T> roots, Func<T, Task<IEnumerable<T>>> referencesOf, CancellationToken cancel = default )
		{
			var used = new HashSet<T>();
			var pending = new Queue<T>( roots );
			while ( pending.TryDequeue( out var asset ) )
			{
				cancel.ThrowIfCancellationRequested();
				if ( !used.Add( asset ) ) continue;
				foreach ( var reference in await referencesOf( asset ) ) pending.Enqueue( reference );
			}
			return used;
		}

		internal static bool IsResourcesPath( string path ) => ResourceRule.NormalizePath( path ).StartsWith( "/resources/", StringComparison.OrdinalIgnoreCase );

		static bool IsReferencePath( string path ) => !string.IsNullOrWhiteSpace( path ) && Path.HasExtension( path )
			&& path.IndexOfAny( [':', '*', '?', '"', '\r', '\n'] ) < 0 && !path.Replace( '\\', '/' ).Split( '/' ).Contains( ".." );

		async Task IncludeLooseReference( string path )
		{
			if ( !IsReferencePath( path ) || !LooseFileAllowed( path, false ) ) return;
			if ( AssetSystem.FindByPath( path ) is { } asset && !string.IsNullOrEmpty( asset.GetCompiledFile() ) ) return;
			var absolute = FileSystem.Mounted.GetFullPath( path );
			if ( !string.IsNullOrEmpty( absolute ) && File.Exists( absolute ) ) await AddFile( absolute, path );
		}

		async Task IncludeResourceDirectories( Project project, CancellationToken cancel )
		{
			foreach ( var root in AllAssetPaths( project ).Where( Directory.Exists ) )
			{
				foreach ( var directory in Directory.EnumerateDirectories( root ).Where( x => string.Equals( Path.GetFileName( x ), "Resources", StringComparison.OrdinalIgnoreCase ) ) )
				{
					foreach ( var file in Directory.EnumerateFiles( directory, "*", SearchOption.AllDirectories ) )
					{
						cancel.ThrowIfCancellationRequested();
						var relative = Path.GetRelativePath( root, file ).NormalizeFilename( true, false );
						if ( !ResourceFileAllowed( relative ) ) continue;
						// Keep standalone files; resource definitions have already been collected as compiled assets.
						if ( AssetSystem.FindByPath( file ) is { } asset && !IsStandaloneSourceFile( asset ) && (asset.IsCompileFailed || !string.IsNullOrEmpty( asset.GetCompiledFile() )) ) continue;
						await AddFile( file, relative );
					}
				}
			}
		}

		// Native resource definitions use the resource extension (.vmat -> .vmat_c).
		// Alternate source formats (.ogg -> .vsnd_c, .png -> .vtex_c) can also be used directly.
		static bool IsStandaloneSourceFile( Asset asset )
		{
			var compiled = asset.GetCompiledFile();
			var resource = compiled?.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) == true ? compiled[..^2] : asset.Path;
			return !string.Equals( Path.GetExtension( asset.GetSourceFile() ?? asset.RelativePath ), Path.GetExtension( resource ), StringComparison.OrdinalIgnoreCase );
		}

		internal static bool ResourceFileAllowed( string path ) => LooseFileAllowed( path, false )
			&& !path.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) && !path.EndsWith( "_d", StringComparison.OrdinalIgnoreCase )
			&& !path.EndsWith( ".meta", StringComparison.OrdinalIgnoreCase );

		static readonly CSharpParseOptions ScriptParseOptions = new( LanguageVersion.Latest, kind: SourceCodeKind.Script );
		static readonly JsonDocumentOptions ScriptJsonOptions = new() { MaxDepth = 512, AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

		static bool IsScriptPath( string path ) => !string.IsNullOrEmpty( path ) && path.EndsWith( ".csx", StringComparison.OrdinalIgnoreCase );

		static bool HasGlobalAttribute( SyntaxList<AttributeListSyntax> attributes ) =>
			attributes.SelectMany( x => x.Attributes ).Any( x => x.Name.ToString().Split( '.' ).Last() is "Global" or "GlobalAttribute" );

		/// <summary>
		/// Finds <c>.csx</c> scripts referenced by collected resources (via type metadata, direct paths, or
		/// <see cref="Asset.GetAdditionalGameFiles"/>) and walks transitive script-to-script references.
		/// </summary>
		List<Asset> FindReferencedScriptAssets( ICollection<Asset> collectedAssets, IEnumerable<Asset> candidateAssets, CancellationToken cancel )
		{
			if ( collectedAssets is null || collectedAssets.Count == 0 || candidateAssets is null ) return [];

			var scriptAssets = new Dictionary<string, Asset>( StringComparer.OrdinalIgnoreCase );
			var allIncluded = true;
			foreach ( var asset in candidateAssets )
			{
				cancel.ThrowIfCancellationRequested();
				var relative = asset?.GetSourceFile( false ) ?? asset?.RelativePath;
				var absolute = asset?.GetSourceFile( true );
				if ( asset is null || !CanCollectAsset( asset ) || !(string.Equals( asset.AssetType?.FileExtension, "csx", StringComparison.OrdinalIgnoreCase ) || IsScriptPath( relative )) ) continue;
				if ( string.IsNullOrEmpty( relative ) || string.IsNullOrEmpty( absolute ) || !File.Exists( absolute ) ) continue;

				scriptAssets[ReviewPath( relative )] = asset;
				if ( !collectedAssets.Contains( asset ) ) allIncluded = false;
			}
			if ( scriptAssets.Count == 0 || allIncluded ) return [];

			var found = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
			var queue = new Queue<string>();
			var pendingSymbols = new HashSet<string>( StringComparer.Ordinal );
			void Enqueue( string path )
			{
				if ( string.IsNullOrWhiteSpace( path ) ) return;
				var normalized = ReviewPath( path );
				if ( scriptAssets.ContainsKey( normalized ) && found.Add( normalized ) ) queue.Enqueue( normalized );
			}
			void ScanJson( JsonElement element, bool inGraphNode = false, bool inGraphProps = false )
			{
				cancel.ThrowIfCancellationRequested();
				if ( element.ValueKind == JsonValueKind.Array )
				{
					foreach ( var item in element.EnumerateArray() ) ScanJson( item, inGraphNode );
				}
				else if ( element.ValueKind == JsonValueKind.Object )
				{
					var isGraph = element.TryGetProperty( "__guid", out _ ) && element.TryGetProperty( "__version", out _ )
						&& element.TryGetProperty( "Nodes", out var nodes ) && nodes.ValueKind == JsonValueKind.Array;
					foreach ( var property in element.EnumerateObject() )
					{
						var isTypeKey = property.Name.Equals( "__type", StringComparison.OrdinalIgnoreCase ) || property.Name == "$type"
							|| (inGraphNode && property.Name == "Type") || (inGraphProps && property.Name == "_type");
						if ( isTypeKey && property.Value.ValueKind == JsonValueKind.String )
						{
							var typeName = property.Value.GetString();
							if ( string.IsNullOrWhiteSpace( typeName ) ) continue;

							var resolved = Game.TypeLibrary?.GetType( typeName ) ?? EditorTypeLibrary?.GetType( typeName );
							if ( resolved is not null )
							{
								if ( IsScriptPath( resolved.SourceFile ) )
								{
									Enqueue( resolved.SourceFile );
									pendingSymbols.Add( resolved.Name );
								}
								continue;
							}

							var simple = typeName.Split( [',', '<', '[', '`'] )[0].Split( ['.', '+'] ).LastOrDefault( x => x.Length > 0 )?.TrimEnd( '?' );
							if ( !string.IsNullOrEmpty( simple ) ) pendingSymbols.Add( simple );
						}
						else ScanJson( property.Value, isGraph && property.Name == "Nodes", inGraphNode && property.Name == "Properties" );
					}
				}
				else if ( element.ValueKind == JsonValueKind.String && IsScriptPath( element.GetString() ) )
				{
					Enqueue( element.GetString() );
				}
			}

			foreach ( var asset in collectedAssets )
			{
				cancel.ThrowIfCancellationRequested();
				var relative = asset.GetSourceFile( false ) ?? asset.RelativePath;
				if ( IsScriptPath( relative ) ) Enqueue( relative );
				foreach ( var gameFile in asset.GetAdditionalGameFiles() )
					if ( IsScriptPath( gameFile ) ) Enqueue( gameFile );

				var sourcePath = asset.GetSourceFile( true );
				if ( string.IsNullOrEmpty( sourcePath ) || !File.Exists( sourcePath ) ) continue;
				if ( asset.AssetType?.IsGameResource != true && !sourcePath.EndsWith( ".scene", StringComparison.OrdinalIgnoreCase ) && !sourcePath.EndsWith( ".prefab", StringComparison.OrdinalIgnoreCase ) ) continue;

				try
				{
					if ( sourcePath.EndsWith( ".scene", StringComparison.OrdinalIgnoreCase ) && SceneResourceCompiler.ReadBake( sourcePath ) is { } baked )
					{
						using var doc = JsonDocument.Parse( baked, ScriptJsonOptions );
						ScanJson( doc.RootElement );
					}
					else
					{
						using var stream = File.OpenRead( sourcePath );
						using var doc = JsonDocument.Parse( stream, ScriptJsonOptions );
						ScanJson( doc.RootElement );
					}
				}
				catch ( Exception e ) when ( e is JsonException or IOException or UnauthorizedAccessException ) { }
			}

			// Avoid reading or parsing any .csx files when nothing referenced a script or unresolved type.
			if ( queue.Count == 0 && pendingSymbols.Count == 0 ) return [];

			var parsed = new Dictionary<string, SyntaxNode>( StringComparer.OrdinalIgnoreCase );
			var symbols = new Dictionary<string, HashSet<string>>( StringComparer.Ordinal );
			void Index( string name, string path )
			{
				if ( string.IsNullOrWhiteSpace( name ) ) return;
				if ( !symbols.TryGetValue( name, out var list ) ) symbols[name] = list = new( StringComparer.OrdinalIgnoreCase );
				list.Add( path );
			}
			void EnqueueSymbol( string name )
			{
				if ( !string.IsNullOrEmpty( name ) && symbols.TryGetValue( name, out var matches ) )
					foreach ( var match in matches ) Enqueue( match );
			}

			foreach ( var (path, asset) in scriptAssets )
			{
				cancel.ThrowIfCancellationRequested();
				try
				{
					var root = CSharpSyntaxTree.ParseText( File.ReadAllText( asset.GetSourceFile( true ) ), ScriptParseOptions, path, cancellationToken: cancel ).GetRoot( cancel );
					parsed[path] = root;
					foreach ( var node in root.DescendantNodes() )
					{
						if ( node is BaseTypeDeclarationSyntax typeDecl ) Index( typeDecl.Identifier.ValueText, path );
						else if ( node is DelegateDeclarationSyntax delegateDecl ) Index( delegateDecl.Identifier.ValueText, path );
					}
					if ( root is CompilationUnitSyntax unit )
					{
						foreach ( var member in unit.Members )
						{
							if ( member is MethodDeclarationSyntax method ) Index( method.Identifier.ValueText, path );
							else if ( member is PropertyDeclarationSyntax property && HasGlobalAttribute( property.AttributeLists ) ) Index( property.Identifier.ValueText, path );
							else if ( member is FieldDeclarationSyntax field && HasGlobalAttribute( field.AttributeLists ) )
								foreach ( var variable in field.Declaration.Variables ) Index( variable.Identifier.ValueText, path );
						}
					}
				}
				catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { }
			}

			foreach ( var symbol in pendingSymbols ) EnqueueSymbol( symbol );

			while ( queue.TryDequeue( out var current ) )
			{
				cancel.ThrowIfCancellationRequested();
				if ( !parsed.TryGetValue( current, out var root ) ) continue;
				foreach ( var node in root.DescendantNodes( n => n is not UsingDirectiveSyntax u || !u.StaticKeyword.IsKind( SyntaxKind.None ) || u.Alias is not null ) )
				{
					if ( node is SimpleNameSyntax name )
					{
						if ( name.Parent is MemberAccessExpressionSyntax ma && ma.Name == name ) continue;
						if ( name.Parent is MemberBindingExpressionSyntax mb && mb.Name == name ) continue;
						if ( name.Parent is NameEqualsSyntax ne && ne.Name == name ) continue;
						if ( name.Parent is NameColonSyntax nc && nc.Name == name ) continue;

						EnqueueSymbol( name.Identifier.ValueText );
						if ( name.Parent is AttributeSyntax ) EnqueueSymbol( name.Identifier.ValueText + "Attribute" );
					}
					else if ( node is LiteralExpressionSyntax literal && literal.IsKind( SyntaxKind.StringLiteralExpression ) && IsScriptPath( literal.Token.ValueText ) )
					{
						Enqueue( literal.Token.ValueText );
					}
				}
			}

			return found.Select( path => scriptAssets[path] ).ToList();
		}
	}
}
