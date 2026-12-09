using System.Text.Json.Serialization;

using System.ComponentModel;

namespace Sandbox;

/// <summary>
/// Describes an item of clothing and implicitly which other items it can be worn with
/// </summary>
[AssetType( Name = "Clothing Definition", Extension = "clothing", Category = "Avatar", Flags = AssetTypeFlags.IncludeThumbnails, IconColor = "#fdea60" )]
public sealed partial class Clothing : GameResource
{

	/// <summary>
	/// Name of the clothing to show in UI.
	/// </summary>
	[Group( "Display", Order = -100 ), Order( -100 )]
	public string Title { get; set; }

	/// <summary>
	/// Legacy subtitle, retained for existing resources and code.
	/// </summary>
	[Obsolete( "Clothing subtitles are no longer displayed." ), Hide, EditorBrowsable( EditorBrowsableState.Never )]
	public string Subtitle { get; set; }

	/// <summary>
	/// Whether this item adds clothing or replaces the player's entire model.
	/// </summary>
	[Group( "Display", Order = -100 ), Order( -98 )]
	public ClothingType Type { get; set; }

	/// <summary>
	/// Determines which settings are available and how the item is equipped.
	/// </summary>
	public enum ClothingType
	{
		/// <summary>
		/// Adds a garment or accessory to the current body.
		/// </summary>
		Clothing,

		/// <summary>
		/// Replaces the body with this item's model and appearance.
		/// </summary>
		[Title( "Player Model" )]
		PlayerModel
	}

	/// <summary>
	/// The garment category. Player models always use Skin.
	/// </summary>
	[Group( "Display", Order = -100 ), Order( -97 )]
	[ShowIf( nameof( Type ), ClothingType.Clothing )]
	public ClothingCategory Category
	{
		get => Type == ClothingType.PlayerModel ? ClothingCategory.Skin : field;
		set;
	}

	/// <summary>
	/// A list of conditional models.
	/// (key) = tag(s), (value) = model
	/// </summary>
	[Feature( "Advanced" ), Category( "Tags & Condition" )]
	[ShowIf( nameof( Type ), ClothingType.Clothing )]
	public Dictionary<string, string> ConditionalModels { get; set; }

	/// <summary>
	/// Tags used to select conditional models on other equipped garments.
	/// </summary>
	[Feature( "Advanced" ), Category( "Tags & Condition" )]
	[Editor( "tags" )]
	[ShowIf( nameof( Type ), ClothingType.Clothing )]
	public string Tags { get; set; }

	public string GetModel( IEnumerable<Clothing> clothingList ) => GetModel( clothingList, default );

	/// <summary>
	///  Tries to get the model for this current clothing. Takes into account any conditional model for other clothing.
	/// </summary>
	public string GetModel( IEnumerable<Clothing> clothingList, TagSet tagset )
	{
		// Example: We're trying to get a hair model.
		// One of the clothing items has a hat tag. So we check the conditional models on our hair
		// If it has hat, we use the hat conditional model.

		// TODO: Don't cycle through a clothing list. Have an Avatar which holds the tags based on the clothing we have.
		// I'm purposefully not doing it right now though, better to wait for Entity stuff to get gone.

		foreach ( var cloth in clothingList )
		{
			if ( !cloth.IsValid() ) continue;
			if ( string.IsNullOrEmpty( cloth.Tags ) ) continue;

			// String array for the current clothing item's tags, so we can check them all.
			var tags = cloth.Tags.Split( " " );

			foreach ( var tag in tags )
			{
				// Do we have a conditional model on this clothing item that matches a tag?
				if ( ConditionalModels != null && ConditionalModels.TryGetValue( tag, out var conditionalModelPath ) )
				{
					return conditionalModelPath;
				}
			}
		}

		if ( tagset is not null )
		{
			foreach ( var tag in tagset.TryGetAll() )
			{
				if ( ConditionalModels is not null && ConditionalModels.TryGetValue( tag, out var conditionalModelPath ) )
					return conditionalModelPath;
			}

			if ( tagset.Contains( "human" ) )
			{
				if ( tagset.Contains( "female" ) && !string.IsNullOrWhiteSpace( HumanAltFemaleModel ) )
				{
					return HumanAltFemaleModel;
				}

				return HumanAltModel;
			}
		}



		// Old Citizen resources retain their original garment model.
#pragma warning disable CS0618
		return Model;
#pragma warning restore CS0618
	}

	/// <summary>
	/// This should be a single word to describe the subcategory, and should match any other items you want to categorize in the same bunch. The work will be tokenized so it can become localized.
	/// </summary>
	[Obsolete]
	[JsonIgnore, Hide]
	public string SubCategory { get; set; }

	/// <summary>
	/// The clothing to parent this too.  It will be displayed as a variation of its parent
	/// </summary>
	[Obsolete]
	[JsonIgnore, Hide]
	public Clothing Parent { get; set; }

	/// <summary>
	/// Legacy Citizen garment model. Retained for existing clothing resources.
	/// </summary>
	[Obsolete( "Use HumanAltModel for Human clothing." )]
	[Hide, EditorBrowsable( EditorBrowsableState.Never )]
	[ResourceType( "vmdl" )]
	[Category( "Clothing Setup" )]
	public string Model { get; set; }

	/// <summary>
	/// The model to bonemerge to the human player when this clothing is equipped.
	/// </summary>
	[Title( "Model" )]
	[ResourceType( "vmdl" )]
	[Category( "Clothing Setup" )]
	[ShowIf( nameof( Type ), ClothingType.Clothing )]
	public string HumanAltModel { get; set; }

	/// <summary>
	/// Optional model for female Human bodies. Falls back to HumanAltModel when unset.
	/// </summary>
	[Title( "Female Model" )]
	[ResourceType( "vmdl" )]
	[Category( "Clothing Setup" )]
	[ShowIf( nameof( Type ), ClothingType.Clothing )]
	public string HumanAltFemaleModel { get; set; }

	/// <summary>
	/// Legacy skin material override. Retained for existing clothing resources.
	/// </summary>
	[Obsolete( "Define body materials in the model and select BodyMaterialGroup instead." )]
	[Hide, EditorBrowsable( EditorBrowsableState.Never )]
	[ResourceType( "vmat" )]
	[Category( "Clothing Setup" )]
	public string SkinMaterial { get; set; }

	/// <summary>
	/// Legacy eye material override. Retained for existing clothing resources.
	/// </summary>
	[Obsolete( "Define body materials in the model and select BodyMaterialGroup instead." )]
	[Hide, EditorBrowsable( EditorBrowsableState.Never )]
	[ResourceType( "vmat" )]
	[Category( "Clothing Setup" )]
	public string EyesMaterial { get; set; }

	/// <summary>
	/// Which material group of the model to use.
	/// </summary>
	[Category( "Clothing Setup" )]
	[ShowIf( nameof( Type ), ClothingType.Clothing )]
	public string MaterialGroup { get; set; }

	/// <summary>
	/// Do we need to lift the heel up?
	/// </summary>
	[Category( "Clothing Setup" )]
	[Range( 0, 1 )]
	[ShowIf( nameof( Type ), ClothingType.Clothing )]
	public float HeelHeight { get; set; }

	/// <summary>
	/// Which slots this clothing takes on "inner" layer.
	/// </summary>
	[BitFlags]
	[Category( "Body Slots" )]
	[ShowIf( nameof( Type ), ClothingType.Clothing )]
	public Slots SlotsUnder { get; set; }

	/// <summary>
	/// Which slots this clothing takes on "outer" layer.
	/// </summary>
	[BitFlags]
	[Category( "Body Slots" )]
	[ShowIf( nameof( Type ), ClothingType.Clothing )]
	public Slots SlotsOver { get; set; }

	/// <summary>
	/// Which body parts of the player model should not show when this clothing is equipped.
	/// </summary>
	[BitFlags]
	[Category( "Clothing Setup" )]
	[ShowIf( nameof( Type ), ClothingType.Clothing )]
	public BodyGroups HideBody { get; set; }

	/// <summary>
	/// How this clothing responds to the avatar's body deforms. Normal reshapes it, None ignores them, and Rigid moves it
	/// without reshaping it, for hard items like earrings or a sword.
	/// </summary>
	[Category( "Clothing Setup" )]
	[ShowIf( nameof( Type ), ClothingType.Clothing )]
	public SkinnedModelRenderer.DeformationModeType DeformationMode { get; set; } = SkinnedModelRenderer.DeformationModeType.Normal;

	/// <summary>
	/// Allows the wearer to choose a tint for this garment or player model.
	/// </summary>
	[Category( "User Customization" )]
	public bool AllowTintSelect { get; set; }

	/// <summary>
	/// Available colors, sampled using the wearer's tint selection.
	/// </summary>
	[Category( "User Customization" )]
	[ShowIf( nameof( ShowTintControls ), true )]
	public Gradient TintSelection { get; set; } = Color.White;

	/// <summary>
	/// Initial position within the tint gradient.
	/// </summary>
	[Category( "User Customization" )]
	[Range( 0, 1 )]
	[ShowIf( nameof( ShowTintControls ), true )]
	public float TintDefault { get; set; } = 0.5f;

	/// <summary>
	/// Whether tint controls apply to the item being authored.
	/// </summary>
	[Hide, JsonIgnore]
	public bool ShowTintControls => AllowTintSelect;

	/// <summary>
	/// Samples the palette at the wearer's selection, using the default when no tint has been chosen.
	/// </summary>
	internal Color GetTintColor( float? tint ) => TintSelection.Evaluate( tint?.Clamp( 0, 1 ) ?? TintDefault );

	/// <summary>
	/// The Steam Item Definition ID for this clothing item, if it's an inventory item
	/// </summary>
	[Feature( "Advanced" ), Category( "Steam Inventory" )]
	public int? SteamItemDefinitionId { get; set; }

	/// <summary>
	/// Can we wear this item?
	/// </summary>
	public bool HasPermissions()
	{
		if ( !SteamItemDefinitionId.HasValue ) return true;

		return Sandbox.Services.Inventory.HasItem( SteamItemDefinitionId.Value );
	}

	public enum ClothingCategory : int
	{
		None,
		Hat,
		HatCap = Hat,
		Hair,
		Skin,
		Footwear,
		Bottoms,
		Tops,
		Gloves,
		Facial,
		Eyewear,
		NecklaceChain,
		EarringStud,
		TShirt,
		Sweatshirt,
		Hoodie,
		Shirt,
		Vest,
		Knitwear,
		Jacket,
		Cardigan,
		Coat,
		Gilet,
		Shorts,
		Trousers,
		Jeans,
		Skirt,
		Socks,
		Heels,
		Sandals,
		Shoes,
		Trainers,
		Boots,
		Slippers,
		Underwear,
		Wristwear,
		Ring,
		Piercing,
		Headwear,
		Fullbody,
		Dress,
		Suit,
		Costume,
		Uniform,
		Bra,
		Underpants,
		HairShort,
		HairMedium,
		HairLong,
		HairUpdo,
		HairSpecial,
		Eyes,
		Eyebrows,
		Eyelashes,
		MakeupLips,
		MakeupEyeshadow,
		MakeupEyeliner,
		MakeupHighlighter,
		MakeupBlush,
		MakeupSpecial,
		ComplexionFreckles,
		ComplexionScars,
		ComplexionAcne,
		FacialHairMustache,
		FacialHairBeard,
		FacialHairStubble,
		FacialHairSideburns,
		FacialHairGoatee,
		GlassesEye,
		GlassesSun,
		GlassesSpecial,
		NecklacePendant,
		NecklaceSpecial,
		EarringDangle,
		EarringSpecial,
		HatBeanie,
		HatFormal,
		HatCostume,
		HatUniform,
		HatSpecial,
		HeadTech,
		HeadBand,
		HeadJewel,
		HeadSpecial,
		WristWatch,
		WristBand,
		WristJewel,
		WristSpecial,
		PierceNose,
		PierceEyebrow,
		PierceSpecial,
	}

	[Flags]
	public enum Slots : int
	{
		/// <summary>
		/// No body slots.
		/// </summary>
		None = 0,

		/// <summary>
		/// Every supported body slot.
		/// </summary>
		All = (1 << 29) - 1,

		Skin = 1 << 0,
		HeadTop = 1 << 1,
		HeadBottom = 1 << 2,
		Face = 1 << 3,
		Chest = 1 << 4,
		LeftArm = 1 << 5,
		RightArm = 1 << 6,
		LeftWrist = 1 << 7,
		RightWrist = 1 << 8,
		LeftHand = 1 << 9,
		RightHand = 1 << 10,
		Groin = 1 << 11,
		LeftThigh = 1 << 12,
		RightThigh = 1 << 13,
		LeftKnee = 1 << 14,
		RightKnee = 1 << 15,
		LeftShin = 1 << 16,
		RightShin = 1 << 17,
		LeftFoot = 1 << 18,
		RightFoot = 1 << 19,
		Glasses = 1 << 20,
		EyeBrows = 1 << 21,
		Eyes = 1 << 22,
		Ears = 1 << 23,
		Lips = 1 << 24,
		Chin = 1 << 25,
		Philtrum = 1 << 26,
		Teeth = 1 << 27,
		Waist = 1 << 28,
	}

	[Flags]
	public enum BodyGroups : int
	{
		Head = 1 << 0,
		Chest = 1 << 1,
		Legs = 1 << 2,
		Hands = 1 << 3,
		Feet = 1 << 4,
	}

	/// <summary>
	/// Return true if this item of clothing can be worn with the target item, at the same time.
	/// </summary>
	public bool CanBeWornWith( Clothing target )
	{
		if ( target is null ) return true;
		if ( target == this ) return false;

		if ( (target.SlotsOver & SlotsOver) != 0 ) return false;
		if ( (target.SlotsUnder & SlotsUnder) != 0 ) return false;

		if ( ReplacesBody && target.ReplacesBody ) return false;

		return true;
	}

	/// <summary>
	/// Icon for this clothing piece.
	/// </summary>
	[Feature( "Icon", Description = "Generate the icon used for the clothing thumbnail" )]
	public IconSetup Icon { get; set; }

	/// <summary>
	/// Camera framing and output settings for a clothing icon.
	/// </summary>
	public struct IconSetup
	{
		/// <summary>
		/// Saved icon image path.
		/// </summary>
		[Hide]
		public string Path { get; set; }
		/// <summary>
		/// View angle preset. Generic chooses a suitable view from the clothing category.
		/// </summary>
		public IconModes Mode { get; set; }

		/// <summary>
		/// Apply a custom offset after fitting the item. Disabled by default so legacy Citizen offsets do not affect Human framing.
		/// </summary>
		public bool UsePositionOffset { get; set; }

		/// <summary>
		/// Camera-relative adjustment to the automatically framed item.
		/// </summary>
		[ShowIf( nameof( UsePositionOffset ), true )]
		public Vector3 PositionOffset { get; set; }

		[Expose]
		public enum IconModes
		{
			Generic,
			CitizenSkin,
			HumanSkin,
			Foot,
			Hand,
			Eyes,
			Head,
			Mouth,
			Chest,
			Wrist,
			Ear,
			Back
		}
	}


	/// <summary>
	/// Dress this sceneobject with the passed clothes. Return the created clothing.
	/// </summary>
	[Obsolete( "We should be using Scene/Components now" )]
	public static List<SceneModel> DressSceneObject( SceneModel citizen, IEnumerable<Clothing> Clothing )
	{
		var created = new List<SceneModel>();
		return created;
	}

	/// <summary>
	/// Is this just a SteamItemDefinitionId. Usually created in the avatar editing scenario.
	/// </summary>
	internal bool IsPlaceholder()
	{
		if ( !SteamItemDefinitionId.HasValue ) return false;
		if ( SteamItemDefinitionId == 0 ) return false;
		if ( !string.IsNullOrEmpty( ResourcePath ) ) return false;

		return true;
	}

	protected override Bitmap CreateAssetTypeIcon( int width, int height )
	{
		return CreateSimpleAssetTypeIcon( "checkroom", width, height, "#fdea60", "black" );
	}

}
