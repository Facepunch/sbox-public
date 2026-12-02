namespace Borealis.Backend;

/// <summary>
/// Draws read attributes from the object, then its lighting, then the pass. Keeping those layers separate lets material
/// objects reuse resolved pass bindings.
/// </summary>
internal sealed partial class BackendContext
{
	BackendParameters objectLayer, lightingLayer;
	int objectLayerVersion, lightingLayerVersion;

	/// <summary>Zero means no object or lighting layer. A change to either advances the epoch.</summary>
	long layerEpoch;
	long layerCounter;

	/// <summary>Interned combo key shared by variant lookups.</summary>
	string layerCombos = "";

	public override void SetObjectAttributes( ShaderParameters objectAttributes, ShaderParameters lightmap = null )
	{
		var o = objectAttributes as BackendParameters;
		var l = lightmap as BackendParameters;
		var ov = o?.Version ?? 0;
		var lv = l?.Version ?? 0;
		if ( ReferenceEquals( o, objectLayer ) && ReferenceEquals( l, lightingLayer ) && ov == objectLayerVersion && lv == lightingLayerVersion ) return;

		(objectLayer, lightingLayer, objectLayerVersion, lightingLayerVersion) = (o, l, ov, lv);
		if ( o is null && l is null )
		{
			layerEpoch = 0;
			layerCombos = "";
			return;
		}

		layerEpoch = ++layerCounter;
		if ( !device.MaterialObjects ) return;

		var cache = device.MaterialCache;
		var ownLayer = o is null ? null : ObjectLayer.Of( o, cache );
		var objectCombos = ownLayer?.Combos ?? "";
		var lightingCombos = l is null ? "" : ObjectLayer.Of( l, cache ).Combos;
		layerCombos = objectCombos.Length == 0 ? lightingCombos : lightingCombos.Length == 0 ? objectCombos : ownLayer.JoinedWith( lightingCombos );
	}

	/// <summary>Return the first object or lighting override and the layer that supplied it.</summary>
	object LayerValue( StringToken name, out BackendParameters from )
	{
		from = null;
		if ( layerEpoch == 0 ) return null;
		if ( objectLayer?.Get( name ) is { } own )
		{
			from = objectLayer;
			return own;
		}

		if ( lightingLayer?.Get( name ) is { } lighting )
		{
			from = lightingLayer;
			return lighting;
		}

		return null;
	}

	object Lookup( StringToken name ) => LayerValue( name, out _ ) ?? attributes.Get( name );

	int? LookupCombo( StringToken name )
	{
		if ( layerEpoch != 0 && (objectLayer?.GetCombo( name ) ?? lightingLayer?.GetCombo( name )) is int set ) return set;
		return attributes.GetCombo( name );
	}
}
