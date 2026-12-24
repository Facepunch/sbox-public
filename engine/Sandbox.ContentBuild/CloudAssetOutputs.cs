using System.Text.Json;

namespace Sandbox.ContentBuild;

/// <summary>
/// Publishes a root's downloaded compiled assets alongside its compiled sources. The ownership record lets
/// a later build remove obsolete downloads and keeps local files outside that ownership.
/// </summary>
static class CloudAssetOutputs
{
	const string Source = "cloud";

	internal static IReadOnlyList<string> Publish( ContentRoot root, Func<string, string> resolve, IReadOnlySet<string> authored, BuildReport report, bool required )
	{
		if ( !File.Exists( root.CloudRuntimeManifest ) ) return [];

		var state = Path.Combine( root.StateDirectory, "cloud-output" );
		var store = new RecordStore( resolve, state );
		store.All.TryGetValue( Source, out var previous );
		var next = new AssetRecord { Source = Source, Job = Guid.NewGuid().ToString( "N" ), CloudSources = new( StringComparer.OrdinalIgnoreCase ) };
		var stampsChanged = false;
		var staged = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
		var staging = Path.Combine( state, "staging" );
		if ( Directory.Exists( staging ) ) Directory.Delete( staging, true );

		try
		{
			var cache = Path.GetFullPath( root.CloudAssetsDirectory ).TrimEnd( Path.DirectorySeparatorChar ) + Path.DirectorySeparatorChar;
			var runtimeFiles = JsonSerializer.Deserialize<string[]>( File.ReadAllText( root.CloudRuntimeManifest ) );
			foreach ( var relative in runtimeFiles )
			{
				if ( authored.Contains( relative ) || resolve( relative ) is not { } target ) continue;
				var source = Path.GetFullPath( Path.Combine( cache, relative ) );
				if ( !source.StartsWith( cache, StringComparison.OrdinalIgnoreCase ) ) continue;
				var recordedSource = previous?.CloudSources?.GetValueOrDefault( source );
				var owned = previous?.Outputs.GetValueOrDefault( relative );
				var incoming = Hashing.Stamp( new FileInfo( source ), recordedSource );
				var targetFile = new FileInfo( target );
				var existing = targetFile.Exists ? Hashing.Stamp( targetFile, owned ) : null;
				// Check the target bytes before replacing a previously owned file.
				if ( existing is not null && existing.Hash != incoming.Hash && ReferenceEquals( existing, owned ) )
					existing = Hashing.Stamp( targetFile );
				var wasOwned = owned is not null && existing?.Hash == owned.Hash;
				if ( existing?.Hash == incoming.Hash )
				{
					// The manifest requires these bytes even when we can't claim the file for cleanup.
					report.OutputHashes[target] = incoming.Hash;
					// Recover ownership of a matching compiled output from a build whose records are gone.
					// A pre-existing uncompiled file can be authored content.
					if ( wasOwned || relative.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) )
					{
						next.Outputs.Add( relative, existing );
						next.CloudSources[source] = incoming;
						stampsChanged |= existing != owned || incoming != recordedSource;
					}
					continue;
				}
				if ( existing is not null && !wasOwned )
				{
					var message = $"Cloud asset {relative} in {root.Mod} differs from the existing file. Kept {target}.";
					if ( required ) throw new IOException( message );
					report.HasCloudConflicts = true;
					report.Warnings.Add( message );
					continue;
				}

				Directory.CreateDirectory( staging );
				var copy = Path.Combine( staging, staged.Count.ToString() );
				File.Copy( source, copy );
				staged.Add( relative, copy );
				report.OutputHashes[target] = incoming.Hash;
				next.Outputs.Add( relative, incoming );
				next.CloudSources[source] = incoming;
			}

			var obsolete = previous?.Outputs
				.Where( x => !next.Outputs.ContainsKey( x.Key ) && resolve( x.Key ) is { } path && File.Exists( path ) && Hashing.File( path ) == x.Value.Hash )
				.Select( x => x.Key ).ToArray() ?? [];
			var sameOwnership = previous is null ? next.Outputs.Count == 0
				: previous.Outputs.Count == next.Outputs.Count && next.Outputs.Keys.All( previous.Outputs.ContainsKey );
			if ( staged.Count == 0 && obsolete.Length == 0 && sameOwnership && !stampsChanged )
				return [];

			return store.Publish( Source, next.Job, next.Outputs.Count == 0 ? null : next, staged, obsolete );
		}
		finally
		{
			if ( Directory.Exists( staging ) ) Directory.Delete( staging, true );
		}
	}
}
