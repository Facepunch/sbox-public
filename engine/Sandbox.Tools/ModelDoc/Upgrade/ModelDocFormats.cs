using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace Sandbox;

public readonly record struct ModelDocFormatInfo( int Version, string Name, Guid Guid );

public static class ModelDocFormats
{
	public const int CurrentVersion = 30;

	private static readonly ModelDocFormatInfo[] s_allFormats =
	[
		new( 0, "modeldoc0", new Guid( "f9448685-4073-448f-9941-85b98b5bc222" ) ),
		new( 1, "modeldoc1", new Guid( "58ca5db2-6eb9-48a2-906e-0c2270413351" ) ),
		new( 2, "modeldoc2", new Guid( "ee125775-3f94-48f8-8cef-4f3ce75fec5c" ) ),
		new( 3, "modeldoc3", new Guid( "ac48daac-562e-4e83-9596-30fb51a48947" ) ),
		new( 4, "modeldoc4", new Guid( "5174cee4-88fa-4104-b1b9-b9f309e5c9b1" ) ),
		new( 5, "modeldoc5", new Guid( "a2858606-7ee8-45be-81e3-3ef994cf363e" ) ),
		new( 6, "modeldoc6", new Guid( "ed1c5641-541e-41b8-b14a-8a78f956c261" ) ),
		new( 7, "modeldoc7", new Guid( "cb911b98-4ae6-4d2f-86d6-fb0751140e0d" ) ),
		new( 8, "modeldoc8", new Guid( "75b2b57b-8ec5-45ed-a47b-59494e3f8305" ) ),
		new( 9, "modeldoc9", new Guid( "56337462-c0bc-4724-b5d6-f553dc63bf25" ) ),
		new( 10, "modeldoc10", new Guid( "cc43752f-597f-4905-8c6e-d20977542710" ) ),
		new( 11, "modeldoc11", new Guid( "15dca431-479f-4091-a79a-872cf068fd97" ) ),
		new( 12, "modeldoc12", new Guid( "4e2cff06-0dad-49d6-a7d8-fa1858788f58" ) ),
		new( 13, "modeldoc13", new Guid( "3fabfdcc-b703-4f0e-a1d0-6da428ed5b90" ) ),
		new( 14, "modeldoc14", new Guid( "738d5e17-c86a-4520-b5ad-865484100d16" ) ),
		new( 15, "modeldoc15", new Guid( "35a38285-d204-4a45-ba2b-bd07f493e7ee" ) ),
		new( 16, "modeldoc16", new Guid( "4ca6466b-7772-4563-b05a-1f2418d2b942" ) ),
		new( 17, "modeldoc17", new Guid( "9361eddc-f0e5-4e77-820a-4377660dc185" ) ),
		new( 18, "modeldoc18", new Guid( "d7af592e-6602-46cd-b5ea-04f1c9ba895c" ) ),
		new( 19, "modeldoc19", new Guid( "3dcd8cce-494b-46b1-994e-f9c0b9b4199d" ) ),
		new( 20, "modeldoc20", new Guid( "ff36e3dc-9222-440b-a4d0-cfb87126ab1f" ) ),
		new( 21, "modeldoc21", new Guid( "75d8e8b6-703f-4717-a1ee-6d587234faff" ) ),
		new( 22, "modeldoc22", new Guid( "2fc77039-1146-4b2d-884b-dd8799587c28" ) ),
		new( 23, "modeldoc23", new Guid( "256c8bff-db7c-48ea-a9dc-cc1b82918c7e" ) ),
		new( 24, "modeldoc24", new Guid( "3cc602c9-066f-48ec-92c4-b105a643953a" ) ),
		new( 25, "modeldoc25", new Guid( "977bd982-f70b-457e-8516-ef7c879a50f9" ) ),
		new( 26, "modeldoc26", new Guid( "d5f71194-b221-4b76-849e-88b30726789a" ) ),
		new( 27, "modeldoc27", new Guid( "25f96eb5-e3f1-43b5-83b9-56cd5d58dfe6" ) ),
		new( 28, "modeldoc28", new Guid( "fb63b6ca-f435-4aa0-a2c7-c66ddc651dca" ) ),
		new( 29, "modeldoc29", new Guid( "3cec427c-1b0e-4d48-a90a-0436f33a6041" ) ),
		new( 30, "modeldoc30", new Guid( "8c2d7a91-9c42-4bf0-883a-5a3b1762d4f1" ) )
	];

	private static readonly ReadOnlyDictionary<string, ModelDocFormatInfo> s_formatsByName = new(
		s_allFormats.ToDictionary( x => x.Name, StringComparer.Ordinal ) );

	private static readonly ReadOnlyDictionary<Guid, ModelDocFormatInfo> s_formatsByGuid = new(
		s_allFormats.ToDictionary( x => x.Guid ) );

	public static IReadOnlyList<ModelDocFormatInfo> All => s_allFormats;

	public static ModelDocFormatInfo Current => s_allFormats[CurrentVersion];

	public static ModelDocFormatInfo GetByVersion( int version )
	{
		if ( version < 0 || version >= s_allFormats.Length )
			throw new ModelDocUpgradeException( $"Unknown modeldoc version 'modeldoc{version}'." );

		return s_allFormats[version];
	}

	public static ModelDocFormatInfo ResolveFromHeader( Kv3Header header )
	{
		ArgumentNullException.ThrowIfNull( header );

		if ( !Guid.TryParse( header.FormatVersion, out var formatGuid ) )
			throw new ModelDocUpgradeException( $"Invalid KV3 format GUID '{header.FormatVersion}'." );

		var hasName = s_formatsByName.TryGetValue( header.FormatName, out var fromName );
		var hasGuid = s_formatsByGuid.TryGetValue( formatGuid, out var fromGuid );

		if ( hasName && hasGuid )
		{
			if ( fromName.Version != fromGuid.Version )
			{
				throw new ModelDocUpgradeException(
					$"ModelDoc format name/GUID mismatch: '{header.FormatName}' does not match '{header.FormatVersion}'." );
			}

			return fromName;
		}

		if ( hasName && !hasGuid )
		{
			throw new ModelDocUpgradeException(
				$"ModelDoc format GUID '{header.FormatVersion}' does not match name '{header.FormatName}'." );
		}

		if ( !hasName && hasGuid )
		{
			throw new ModelDocUpgradeException(
				$"ModelDoc format name '{header.FormatName}' does not match GUID '{header.FormatVersion}'." );
		}

		throw new ModelDocUpgradeException(
			$"Unsupported KV3 format '{header.FormatName}' ({header.FormatVersion}). Expected modeldoc0..modeldoc{CurrentVersion}." );
	}
}
