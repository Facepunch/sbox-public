using NativeEngine;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace Sandbox.Mounting;

partial class SteamIntegration
{
	public IReadOnlyDictionary<ulong, BaseFileSystem> GetInstalledWorkshopItems( long appId, string installPath )
	{
		installPath ??= SteamNative.Apps.GetAppInstallDir( (int)appId );
		var items = new Dictionary<ulong, BaseFileSystem>();
		if ( string.IsNullOrEmpty( installPath ) ) return items;

		var common = new DirectoryInfo( installPath ).Parent;
		if ( !string.Equals( common?.Name, "common", StringComparison.OrdinalIgnoreCase )
			|| !string.Equals( common.Parent?.Name, "steamapps", StringComparison.OrdinalIgnoreCase ) ) return items;

		var app = appId.ToString( CultureInfo.InvariantCulture );
		var workshop = Path.Combine( common.Parent.FullName, "workshop" );
		var manifest = Path.Combine( workshop, $"appworkshop_{app}.acf" );
		try
		{
			if ( !File.Exists( manifest ) ) return items;
			var json = EngineGlue.KeyValuesToJson( File.ReadAllText( manifest ) );
			if ( json is null ) return items;
			using var doc = JsonDocument.Parse( json );
			if ( doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty( "appid", out var id )
				|| id.ToString() != app || !doc.RootElement.TryGetProperty( "WorkshopItemsInstalled", out var installed )
				|| installed.ValueKind != JsonValueKind.Object ) return items;

			// Only Steam's installed entries qualify. An old download can still have a directory here.
			foreach ( var entry in installed.EnumerateObject() )
			{
				if ( !ulong.TryParse( entry.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var itemId ) || itemId == 0 ) continue;
				var dir = new DirectoryInfo( Path.Combine( workshop, "content", app, itemId.ToString( CultureInfo.InvariantCulture ) ) );
				if ( dir.Exists && !dir.Attributes.HasFlag( FileAttributes.ReparsePoint ) )
					items[itemId] = new LocalFileSystem( dir.FullName, makereadonly: true );
			}
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException or JsonException )
		{
			Log.Warning( $"Could not read installed Workshop items for Steam app {app}: {e.Message}" );
		}

		return items;
	}
}
