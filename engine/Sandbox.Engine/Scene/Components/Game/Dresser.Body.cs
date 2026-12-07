namespace Sandbox;

public sealed partial class Dresser
{
	private (Model Model, ulong BodyGroups, string MaterialGroup)? _originalBody;
	private Model _appliedBodyModel;
	private ClothingContainer.ClothingEntry _activeBodyEntry;
	private Color? _originalBodyTint;
	private bool _hasSkinAttributes;
	private bool _hasEyeAttributes;

	private Clothing ActiveBody => _activeBodyEntry?.Clothing;

	private Sandbox.Clothing.Slots AllowedSlots => ActiveBody?.AllowedSlots
		?? (IsHumanBody( BodyTarget?.Model ) ? Sandbox.Clothing.Slots.All : Sandbox.Clothing.Slots.None);

	// Restricted custom bodies keep their authored appearance while accepting selected accessories.
	private bool SupportsHumanAppearance => AllowedSlots == Sandbox.Clothing.Slots.All
		|| (AllowedSlots != Sandbox.Clothing.Slots.None && IsHumanBody( BodyTarget?.Model ));

	private static bool IsHumanBody( Model model ) =>
		(model?.BaseModel ?? model)?.Name.StartsWith( "models/citizen_human/", StringComparison.OrdinalIgnoreCase ) == true;

	/// <summary>
	/// An externally assigned model becomes the new baseline; internal swaps and same-model reloads retain it.
	/// </summary>
	private void OnBodyModelChanged()
	{
		if ( _settingAppearance )
			return;

		if ( BodyTarget.Model != _appliedBodyModel )
		{
			_originalBody = null;
			_activeBodyEntry = null;
			_appliedBodyModel = BodyTarget.Model;
		}

		UpdateAppearance();
	}

	/// <summary>
	/// Applies a body replacement before choosing garments, or restores the renderer's original body when removed.
	/// </summary>
	private void ApplyBodyReplacement( ClothingContainer outfit, SkinnedModelRenderer body )
	{
		_originalBody ??= (body.Model, body.BodyGroups, body.MaterialGroup);
		_activeBodyEntry = outfit.Clothing?.LastOrDefault( x => IsValidBodyReplacement( x?.Clothing ) );

		// ModelChanged fires while changing bodies. Appearance waits until the baseline is installed.
		_settingAppearance = true;
		try
		{
			body.ClearMaterialOverrides();
			if ( ActiveBody is not null )
			{
				body.Model = Model.Load( ActiveBody.BodyModel );
				body.BodyGroups = ActiveBody.BodyGroupMask ?? body.Model.Parts.DefaultMask;
				body.MaterialGroup = ActiveBody.BodyMaterialGroup;
			}
			else
			{
				var original = _originalBody.Value;
				body.Model = original.Model;
				body.BodyGroups = original.BodyGroups;
				body.MaterialGroup = original.MaterialGroup;
			}
		}
		finally
		{
			_appliedBodyModel = body.Model;
			_settingAppearance = false;
		}
	}

	private static bool IsValidBodyReplacement( Clothing clothing ) =>
		clothing?.ReplacesBody == true && IsValidModel( clothing.BodyModel );

	private void UpdateBodyTint()
	{
		if ( ActiveBody is not { AllowTintSelect: true } body )
		{
			RestoreBodyTint();
			return;
		}

		_originalBodyTint ??= BodyTarget.Tint;
		var tint = _clothingTints.GetValueOrDefault( GetTintKey( _activeBodyEntry ), _activeBodyEntry.Tint );
		BodyTarget.Tint = body.GetTintColor( tint );
	}

	private void RestoreBodyTint()
	{
		if ( _originalBodyTint is { } tint && BodyTarget.IsValid() )
			BodyTarget.Tint = tint;

		_originalBodyTint = null;
	}

	/// <summary>
	/// Removes only the appearance attributes written by this Dresser when switching to a custom body.
	/// </summary>
	private void ClearAppearanceAttributes()
	{
		var attributes = BodyTarget.Attributes;
		if ( _hasSkinAttributes )
		{
			attributes.DeleteValue( "skin_age", static ( a, k ) => a.DeleteFloatValue( k ) );
			attributes.DeleteValue( "skin_tint", static ( a, k ) => a.DeleteFloatValue( k ) );
			_hasSkinAttributes = false;

#pragma warning disable CS0618
			if ( BodyTarget.Animation.Graph is not null )
			{
				BodyTarget.Animation.Parameters.Set( "scale_height", 1.0f, persist: true );
			}
			else
			{
				BodyTarget.Set( "scale_height", 1.0f );
			}
#pragma warning restore CS0618
		}

		if ( _hasEyeAttributes )
		{
			attributes.DeleteValue( "eye_color", static ( a, k ) => a.DeleteVector4DValue( k ) );
			attributes.DeleteValue( "eye_align", static ( a, k ) => a.DeleteVector2DValue( k ) );
			_hasEyeAttributes = false;
		}
	}
}
