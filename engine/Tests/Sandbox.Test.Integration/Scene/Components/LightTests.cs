using System;

namespace SceneTests.Components;

[TestClass]
public partial class LightComponentTest
{
	/// <summary>
	/// Finds the scene object of the given type that was created by the given component,
	/// using the internal SceneObject.Component back-reference. Returns null when the
	/// component has no live scene object (SceneWorld.SceneObjects filters invalid handles).
	/// </summary>
	static T FindSceneObjectFor<T>( Scene scene, Component component ) where T : SceneObject
	{
		return scene.SceneWorld.SceneObjects.OfType<T>().FirstOrDefault( x => x.Component == component );
	}

	/// <summary>
	/// Serializes a GameObject to json, destroys the original, then deserializes the json
	/// back into the scene and enables it - the standard save/load round trip idiom used
	/// by the integration tests.
	/// </summary>
	static GameObject SerializeRoundTrip( Scene scene, GameObject go )
	{
		var json = go.Serialize().ToJsonString();

		go.Destroy();
		scene.ProcessDeletes();

		var jsonObject = Json.ParseToJsonObject( json );
		SceneUtility.MakeIdGuidsUnique( jsonObject );

		var clone = new GameObject( false );
		clone.Deserialize( jsonObject );
		clone.Enabled = true;

		return clone;
	}

	/// <summary>
	/// Legacy light data keeps its HDR tint and rendered brightness without any of the new properties.
	/// </summary>
	[TestMethod]
	[DataRow( typeof( PointLight ) )]
	[DataRow( typeof( SpotLight ) )]
	[DataRow( typeof( DirectionalLight ) )]
	public void LegacyLightColorIsPreserved( Type lightType )
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		var go = scene.CreateObject();
		var light = (Light)go.Components.Create( lightType );
		var tint = new Color( 4.0f, 2.0f, 0.5f, 0.35f );
		light.LightColor = tint;

		var json = go.Serialize();
		var component = json["Components"][0].AsObject();
		Assert.IsTrue( component.ContainsKey( "LightColor" ) );
		Assert.IsFalse( component.ContainsKey( "Tint" ) );
		component.Remove( "Intensity" );
		Assert.IsFalse( component.ContainsKey( "UseTemperature" ) );
		component.Remove( "Temperature" );
		foreach ( var name in component.Select( x => x.Key ).Where( x => x.StartsWith( "Animation", StringComparison.Ordinal ) ).ToArray() )
		{
			component.Remove( name );
		}

		component.Remove( "__version" );
		go.Destroy();
		scene.ProcessDeletes();

		SceneUtility.MakeIdGuidsUnique( json );
		var clone = new GameObject( false );
		clone.Deserialize( json );
		clone.Enabled = true;
		var loaded = clone.Components.Get<Light>();

		Assert.AreEqual( tint, loaded.LightColor );
		Assert.AreEqual( 1.0f, loaded.Intensity );
		Assert.AreEqual( 6500.0f, loaded.Temperature );
		Assert.IsFalse( loaded.AnimationEnabled );
		Assert.AreEqual( (Vector3)tint, (Vector3)loaded.SceneObject.LightColor );

		// Existing scripts and animation tracks still write LightColor directly.
		loaded.LightColor = new Color( 8.0f, 0.25f, 1.0f );
		Assert.AreEqual( loaded.LightColor, loaded.SceneObject.LightColor );

		clone.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// New lights default to pure white, while omitted tints in legacy data retain the original color.
	/// </summary>
	[TestMethod]
	[DataRow( typeof( PointLight ), 0 )]
	[DataRow( typeof( SpotLight ), 0 )]
	[DataRow( typeof( DirectionalLight ), 0 )]
	[DataRow( typeof( PointLight ), 1 )]
	[DataRow( typeof( SpotLight ), 1 )]
	[DataRow( typeof( DirectionalLight ), 1 )]
	public void LightTintDefaultsPreserveLegacyScenes( Type lightType, int version )
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		var go = scene.CreateObject();
		var light = (Light)go.Components.Create( lightType );
		Assert.AreEqual( Color.White, light.LightColor );
		Assert.AreEqual( Vector3.One, (Vector3)light.SceneObject.LightColor );

		var json = go.Serialize();
		var component = json["Components"][0].AsObject();
		Assert.AreEqual( 1, component["__version"].GetValue<int>() );
		component.Remove( "LightColor" );
		component["__version"] = version;
		go.Destroy();
		scene.ProcessDeletes();

		SceneUtility.MakeIdGuidsUnique( json );
		var clone = new GameObject( false );
		clone.Deserialize( json );
		clone.Enabled = true;
		var loaded = clone.Components.Get<Light>();
		var expected = version == 0 ? (Color)"#E9FAFF" : Color.White;
		Assert.AreEqual( expected, loaded.LightColor );
		Assert.AreEqual( (Vector3)expected, (Vector3)loaded.SceneObject.LightColor );

		clone.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Intensity and temperature affect live lights, including edits while disabled, without changing the tint.
	/// </summary>
	[TestMethod]
	[DataRow( typeof( PointLight ) )]
	[DataRow( typeof( SpotLight ) )]
	[DataRow( typeof( DirectionalLight ) )]
	public void LightIntensityAndTemperatureUpdateRenderedColor( Type lightType )
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		var light = (Light)scene.CreateObject().Components.Create( lightType, false );
		light.LightColor = Color.White;
		light.Intensity = 2.0f;
		light.Enabled = true;

		Assert.AreEqual( new Vector3( 2.0f ), (Vector3)light.SceneObject.LightColor );

		foreach ( var kelvin in new[] { 6499.0f, 6501.0f } )
		{
			light.Temperature = kelvin;
			var nearWhite = light.SceneObject.LightColor;
			Assert.AreEqual( 2.0f, nearWhite.r, 0.005f );
			Assert.AreEqual( 2.0f, nearWhite.g, 0.005f );
			Assert.AreEqual( 2.0f, nearWhite.b, 0.005f );
		}

		light.Temperature = 3000.0f;
		var warm = light.SceneObject.LightColor;
		Assert.AreEqual( 2.0f, warm.r, 0.001f );
		Assert.IsTrue( warm.r > warm.g && warm.g > warm.b );

		var tint = new Color( 0.25f, 0.5f, 1.0f );
		light.LightColor = tint;
		Assert.AreEqual( warm * tint, light.SceneObject.LightColor );
		light.Temperature = 12000.0f;
		var cool = light.SceneObject.LightColor;
		Assert.IsTrue( cool.b > cool.g && cool.g > cool.r );
		light.Intensity = 0.0f;
		Assert.AreEqual( Vector3.Zero, (Vector3)light.SceneObject.LightColor );

		light.Enabled = false;
		light.Intensity = 3.0f;
		light.Temperature = 6500.0f;
		light.Enabled = true;
		Assert.AreEqual( (Vector3)tint * 3.0f, (Vector3)light.SceneObject.LightColor );
		Assert.AreEqual( tint, light.LightColor );

		light.GameObject.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Saving and reloading light emission settings preserves both the authored tint and final rendered color.
	/// </summary>
	[TestMethod]
	[DataRow( typeof( PointLight ) )]
	[DataRow( typeof( SpotLight ) )]
	[DataRow( typeof( DirectionalLight ) )]
	public void LightEmissionSettingsRoundTrip( Type lightType )
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		var go = scene.CreateObject();
		var light = (Light)go.Components.Create( lightType );
		var tint = new Color( 4.0f, 0.75f, 0.5f );
		light.LightColor = tint;
		light.Intensity = 2.5f;
		light.Temperature = 3200.0f;
		var rendered = light.SceneObject.LightColor;

		var loaded = SerializeRoundTrip( scene, go ).Components.Get<Light>();
		Assert.AreEqual( tint, loaded.LightColor );
		Assert.AreEqual( 2.5f, loaded.Intensity );
		Assert.AreEqual( 3200.0f, loaded.Temperature );
		Assert.AreEqual( rendered, loaded.SceneObject.LightColor );

		loaded.GameObject.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Invalid emission inputs cannot produce negative intensity or invalid temperature calculations.
	/// </summary>
	[TestMethod]
	public void LightEmissionInputLimits()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		var light = scene.CreateObject().Components.Create<PointLight>();
		light.LightColor = Color.White;
		light.Intensity = -1.0f;
		Assert.AreEqual( 0.0f, light.Intensity );
		light.Intensity = float.NaN;
		Assert.AreEqual( 1.0f, light.Intensity );
		light.Intensity = 100.0f;
		Assert.AreEqual( 100.0f, light.Intensity, "HDR intensity must not be capped at the inspector slider's maximum" );

		foreach ( var (input, expected) in new[] { (0.0f, 1000.0f), (50000.0f, 40000.0f), (float.NaN, 6500.0f) } )
		{
			light.Temperature = input;
			Assert.AreEqual( expected, light.Temperature );
			var color = light.SceneObject.LightColor;
			Assert.IsTrue( float.IsFinite( color.r ) && float.IsFinite( color.g ) && float.IsFinite( color.b ) );
		}

		light.GameObject.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Enabling a PointLight creates a ScenePointLight in the scene world with the component's
	/// defaults applied, tags the GameObject with "light"/"light_point", disabling deletes the
	/// scene object, re-enabling creates a fresh one, and destroying the GameObject tears it down.
	/// </summary>
	[TestMethod]
	public void PointLightLifecycle()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var light = go.Components.Create<PointLight>();

		var so = FindSceneObjectFor<ScenePointLight>( scene, light );
		Assert.IsNotNull( so, "Enabling a PointLight should create a ScenePointLight" );
		Assert.IsTrue( so.IsValid() );
		Assert.IsTrue( go.Tags.Has( "light" ), "Light components should tag their GameObject with 'light'" );
		Assert.IsTrue( go.Tags.Has( "light_point" ), "PointLight should tag its GameObject with 'light_point'" );
		Assert.AreEqual( 400.0f, so.Radius, 0.001f, "Default radius should be applied to the scene object" );

		light.Enabled = false;

		Assert.IsFalse( so.IsValid(), "Disabling the component should delete the scene object" );
		Assert.IsNull( FindSceneObjectFor<ScenePointLight>( scene, light ) );

		light.Enabled = true;

		var second = FindSceneObjectFor<ScenePointLight>( scene, light );
		Assert.IsNotNull( second, "Re-enabling should create a new scene object" );
		Assert.AreNotSame( so, second, "Re-enabling should not resurrect the old scene object" );

		go.Destroy();
		scene.ProcessDeletes();

		Assert.IsFalse( second.IsValid(), "Destroying the GameObject should delete the scene object" );
		Assert.AreEqual( 0, scene.SceneWorld.SceneObjects.OfType<ScenePointLight>().Count() );
	}

	/// <summary>
	/// Enabling a SpotLight creates a SceneSpotLight carrying the component's default radius,
	/// cone angles, falloff and the "light_spot" tag; disabling deletes the scene object.
	/// </summary>
	[TestMethod]
	public void SpotLightLifecycle()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var light = go.Components.Create<SpotLight>();

		var so = FindSceneObjectFor<SceneSpotLight>( scene, light );
		Assert.IsNotNull( so, "Enabling a SpotLight should create a SceneSpotLight" );
		Assert.IsTrue( go.Tags.Has( "light_spot" ) );
		Assert.AreEqual( 500.0f, so.Radius, 0.001f, "Default radius should be applied" );
		Assert.AreEqual( 45.0f, so.ConeOuter, 0.1f, "Default outer cone should be applied" );
		Assert.AreEqual( 15.0f, so.ConeInner, 0.1f, "Default inner cone should be applied" );
		Assert.AreEqual( 1.0f, so.FallOff, 0.001f, "FallOff is hardcoded to 1 on creation" );

		light.Enabled = false;

		Assert.IsFalse( so.IsValid(), "Disabling the component should delete the scene object" );
		Assert.IsNull( FindSceneObjectFor<SceneSpotLight>( scene, light ) );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Enabling a DirectionalLight creates a SceneDirectionalLight with the default shadow
	/// cascade setup and the "light_directional" tag; disabling deletes the scene object.
	/// </summary>
	[TestMethod]
	public void DirectionalLightLifecycle()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var light = go.Components.Create<DirectionalLight>();

		var so = FindSceneObjectFor<SceneDirectionalLight>( scene, light );
		Assert.IsNotNull( so, "Enabling a DirectionalLight should create a SceneDirectionalLight" );
		Assert.IsTrue( go.Tags.Has( "light_directional" ) );
		Assert.AreEqual( 4, so.ShadowCascadeCount, "Default cascade count should be applied" );
		Assert.AreEqual( 0.91f, so.ShadowCascadeSplitRatio, 0.01f, "Default split ratio should be applied" );

		light.Enabled = false;

		Assert.IsFalse( so.IsValid(), "Disabling the component should delete the scene object" );
		Assert.IsNull( FindSceneObjectFor<SceneDirectionalLight>( scene, light ) );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Property setters on a live PointLight write through to the scene object: color, radius,
	/// quadratic attenuation, shadow enable, and the managed shadow bias/hardness values.
	/// The component keeps its own state exactly as set.
	/// </summary>
	[TestMethod]
	public void PointLightSettersPropagate()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var light = go.Components.Create<PointLight>();
		var so = FindSceneObjectFor<ScenePointLight>( scene, light );

		light.LightColor = new Color( 0.25f, 0.5f, 0.75f );
		light.Radius = 123.0f;
		light.Attenuation = 2.5f;
		light.Shadows = false;
		light.ShadowBias = 0.25f;
		light.ShadowHardness = 0.5f;

		Assert.AreEqual( new Color( 0.25f, 0.5f, 0.75f ), light.LightColor );
		Assert.AreEqual( 123.0f, light.Radius );
		Assert.AreEqual( 2.5f, light.Attenuation );
		Assert.IsFalse( light.Shadows );

		Assert.AreEqual( 0.25f, so.LightColor.r, 0.001f );
		Assert.AreEqual( 0.5f, so.LightColor.g, 0.001f );
		Assert.AreEqual( 0.75f, so.LightColor.b, 0.001f );
		Assert.AreEqual( 123.0f, so.Radius, 0.001f );
		Assert.AreEqual( 2.5f, so.QuadraticAttenuation, 0.01f );
		Assert.IsFalse( so.ShadowsEnabled );
		Assert.AreEqual( 0.25f, so.ShadowBias );
		Assert.AreEqual( 0.5f, so.ShadowHardness );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Cone angle, radius and attenuation setters on a live SpotLight write through to the
	/// SceneSpotLight's native theta/phi/radius/attenuation values.
	/// </summary>
	[TestMethod]
	public void SpotLightConeSettersPropagate()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var light = go.Components.Create<SpotLight>();
		var so = FindSceneObjectFor<SceneSpotLight>( scene, light );

		light.ConeOuter = 60.0f;
		light.ConeInner = 30.0f;
		light.Radius = 250.0f;
		light.Attenuation = 0.5f;

		Assert.AreEqual( 60.0f, light.ConeOuter );
		Assert.AreEqual( 30.0f, light.ConeInner );

		Assert.AreEqual( 60.0f, so.ConeOuter, 0.1f );
		Assert.AreEqual( 30.0f, so.ConeInner, 0.1f );
		Assert.AreEqual( 250.0f, so.Radius, 0.001f );
		Assert.AreEqual( 0.5f, so.QuadraticAttenuation, 0.01f );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Shadow cascade count and split ratio setters on a live DirectionalLight write through
	/// to the SceneDirectionalLight.
	/// </summary>
	[TestMethod]
	public void DirectionalLightCascadeSettersPropagate()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var light = go.Components.Create<DirectionalLight>();
		var so = FindSceneObjectFor<SceneDirectionalLight>( scene, light );

		light.ShadowCascadeCount = 2;
		light.ShadowCascadeSplitRatio = 0.5f;

		Assert.AreEqual( 2, light.ShadowCascadeCount );
		Assert.AreEqual( 2, so.ShadowCascadeCount );
		Assert.AreEqual( 0.5f, so.ShadowCascadeSplitRatio, 0.01f );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// The Contribution flags map onto the scene object's RenderDiffuse/RenderSpecular/
	/// RenderTransmissive switches (all on by default), and the fog mode/strength properties
	/// write through to FogLighting and FogStrength.
	/// </summary>
	[TestMethod]
	public void LightContributionAndFogPropagate()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var light = go.Components.Create<PointLight>();
		var so = FindSceneObjectFor<ScenePointLight>( scene, light );

		Assert.IsTrue( so.RenderDiffuse, "Diffuse contribution should default on" );
		Assert.IsTrue( so.RenderSpecular, "Specular contribution should default on" );
		Assert.IsTrue( so.RenderTransmissive, "Transmissive contribution should default on" );
		Assert.AreEqual( SceneLight.FogLightingMode.Dynamic, so.FogLighting, "Fog should default to Dynamic" );

		light.Contribution = Light.LightContribution.Diffuse;

		Assert.IsTrue( so.RenderDiffuse );
		Assert.IsFalse( so.RenderSpecular, "Removing the Specular flag should turn off specular rendering" );
		Assert.IsFalse( so.RenderTransmissive, "Removing the Transmissive flag should turn off transmissive rendering" );

		light.FogMode = Light.FogInfluence.Disabled;
		light.FogStrength = 0.25f;

		Assert.AreEqual( SceneLight.FogLightingMode.None, so.FogLighting );
		Assert.AreEqual( 0.25f, so.FogStrength, 0.001f );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// A PointLight created disabled has no scene object; properties configured while disabled
	/// are all applied to the scene object created when the component is finally enabled.
	/// </summary>
	[TestMethod]
	public void PointLightConfiguredBeforeEnable()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var light = go.Components.Create<PointLight>( false );

		light.LightColor = Color.Red;
		light.Radius = 64.0f;
		light.Attenuation = 0.0f;
		light.Shadows = false;

		Assert.IsNull( FindSceneObjectFor<ScenePointLight>( scene, light ), "No scene object should exist while disabled" );

		light.Enabled = true;

		var so = FindSceneObjectFor<ScenePointLight>( scene, light );
		Assert.IsNotNull( so );
		Assert.AreEqual( 64.0f, so.Radius, 0.001f );
		Assert.AreEqual( 0.0f, so.QuadraticAttenuation, 0.01f );
		Assert.IsFalse( so.ShadowsEnabled );
		Assert.AreEqual( 1.0f, so.LightColor.r, 0.001f );
		Assert.AreEqual( 0.0f, so.LightColor.g, 0.001f );
		Assert.AreEqual( 0.0f, so.LightColor.b, 0.001f );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Lights subscribe to their GameObject's transform-changed event, so moving or rotating
	/// the GameObject moves the scene object - pinned here after a game tick, which is the
	/// state a frame would render with.
	/// </summary>
	[TestMethod]
	public void LightFollowsGameObjectTransform()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var light = go.Components.Create<SpotLight>();
		var so = FindSceneObjectFor<SceneSpotLight>( scene, light );

		var pos = new Vector3( 100, 200, 300 );
		var rot = Rotation.From( 30, 60, 0 );

		go.WorldPosition = pos;
		go.WorldRotation = rot;

		scene.GameTick();

		Assert.IsTrue( so.Position.Distance( pos ) < 0.01f, "Scene object should follow the GameObject position" );
		Assert.IsTrue( so.Rotation.Distance( rot ) < 0.01f, "Scene object should follow the GameObject rotation" );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// A PointLight with non-default color, radius, attenuation, shadows, fog and contribution
	/// values survives a GameObject json serialize/deserialize round trip, and the deserialized
	/// component creates a live scene object when enabled.
	/// </summary>
	[TestMethod]
	public void PointLightSerializationRoundTrip()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var light = go.Components.Create<PointLight>();
		light.LightColor = new Color( 0.1f, 0.2f, 0.3f );
		light.Radius = 222.0f;
		light.Attenuation = 3.0f;
		light.Shadows = false;
		light.FogStrength = 0.5f;
		light.FogMode = Light.FogInfluence.WithoutShadows;
		light.Contribution = Light.LightContribution.Diffuse | Light.LightContribution.Specular;

		var clone = SerializeRoundTrip( scene, go );
		var loaded = clone.Components.Get<PointLight>();

		Assert.IsNotNull( loaded, "Deserialized GameObject should have a PointLight" );
		Assert.AreEqual( new Color( 0.1f, 0.2f, 0.3f ), loaded.LightColor );
		Assert.AreEqual( 222.0f, loaded.Radius );
		Assert.AreEqual( 3.0f, loaded.Attenuation );
		Assert.IsFalse( loaded.Shadows );
		Assert.AreEqual( 0.5f, loaded.FogStrength );
		Assert.AreEqual( Light.FogInfluence.WithoutShadows, loaded.FogMode );
		Assert.AreEqual( Light.LightContribution.Diffuse | Light.LightContribution.Specular, loaded.Contribution );

		var so = FindSceneObjectFor<ScenePointLight>( scene, loaded );
		Assert.IsNotNull( so, "Deserialized light should create its scene object when enabled" );
		Assert.AreEqual( 222.0f, so.Radius, 0.001f );
		Assert.IsFalse( so.ShadowsEnabled );

		clone.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// A SpotLight's cone angles, radius and attenuation survive a serialize/deserialize
	/// round trip and are applied to the recreated scene object.
	/// </summary>
	[TestMethod]
	public void SpotLightSerializationRoundTrip()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var light = go.Components.Create<SpotLight>();
		light.ConeOuter = 60.0f;
		light.ConeInner = 30.0f;
		light.Radius = 250.0f;
		light.Attenuation = 0.5f;

		var clone = SerializeRoundTrip( scene, go );
		var loaded = clone.Components.Get<SpotLight>();

		Assert.IsNotNull( loaded, "Deserialized GameObject should have a SpotLight" );
		Assert.AreEqual( 60.0f, loaded.ConeOuter );
		Assert.AreEqual( 30.0f, loaded.ConeInner );
		Assert.AreEqual( 250.0f, loaded.Radius );
		Assert.AreEqual( 0.5f, loaded.Attenuation );

		var so = FindSceneObjectFor<SceneSpotLight>( scene, loaded );
		Assert.IsNotNull( so );
		Assert.AreEqual( 60.0f, so.ConeOuter, 0.1f );
		Assert.AreEqual( 30.0f, so.ConeInner, 0.1f );

		clone.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// An AreaLight's emitter and beam survive a serialize/deserialize round trip and reach the recreated scene object.
	/// </summary>
	[TestMethod]
	public void AreaLightSerializationRoundTrip()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var light = go.Components.Create<AreaLight>();
		light.Radius = 250;
		light.Size = new Vector2( 60, 80 );
		light.NormalizeEnergy = false;
		light.Spread = 40;
		light.EdgeSharpness = 0.75f;

		var clone = SerializeRoundTrip( scene, go );
		var loaded = clone.Components.Get<AreaLight>();
		Assert.IsNotNull( loaded, "Deserialized GameObject should have an AreaLight" );

		var so = FindSceneObjectFor<SceneAreaLight>( scene, loaded );
		Assert.IsNotNull( so );
		Assert.AreEqual( 250, so.Reach, 1e-3f );
		Assert.AreEqual( 300, so.Radius, 1e-3f, "from the centre, a corner further than from the surface" );
		Assert.AreEqual( new Vector2( 60, 80 ), so.Size );
		Assert.IsFalse( so.NormalizeEnergy );
		Assert.AreEqual( 40, so.Spread );
		Assert.AreEqual( 0.75f, so.EdgeSharpness );
		Assert.AreEqual( new Borealis.AreaLightShape { Size = new Vector2( 60, 80 ), NormalizeEnergy = false }.WithBeam( 40, 0.75f ), so.Emitter );

		clone.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Changing an AreaLight changes its scene object, its bounds and what the renderer packs. Its reach stays when it's resized.
	/// </summary>
	[TestMethod]
	public void AreaLightFollowsItsProperties()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		go.WorldPosition = new Vector3( 100, 0, 0 );
		var light = go.Components.Create<AreaLight>();
		var so = FindSceneObjectFor<SceneAreaLight>( scene, light );
		Assert.IsNotNull( so );
		Assert.IsTrue( go.Tags.Has( "light_area" ) );

		light.Radius = 200;
		light.Size = new Vector2( 6, 8 );
		Assert.AreEqual( 200, so.Reach, 1e-3f );
		Assert.AreEqual( 205, so.Radius, 1e-3f );

		// Facing +x: nothing behind it, its radius every other way
		Assert.AreEqual( 100, so.Bounds.Mins.x, 1e-2f );
		Assert.AreEqual( 305, so.Bounds.Maxs.x, 1e-2f );
		Assert.AreEqual( new Vector2( -205, 205 ), new Vector2( so.Bounds.Mins.y, so.Bounds.Maxs.y ) );

		// Lights everything in front until its beam is narrowed, which follows its size
		light.EdgeSharpness = 0.8f;
		Assert.AreEqual( 0, so.Emitter.DoorLength );
		light.Spread = 30;
		var length = so.Emitter.DoorLength;
		Assert.AreNotEqual( 0, length );
		light.Size = new Vector2( 12, 16 );
		Assert.AreEqual( length * 2, so.Emitter.DoorLength, 1e-2f );
		light.Size = new Vector2( 6, 8 );

		Sandbox.Rendering.LightPacking.Pack( so, out var packed, out _, out _ );
		Assert.AreNotEqual( 0u, packed.Flags & Borealis.Features.LightBinnerFeature.AreaLight );
		Assert.AreEqual( new Vector2( 3, 4 ), packed.ShapeSize );
		Assert.AreEqual( 205, packed.Radius, 1e-3f );
		Assert.AreEqual( length, packed.SpotLightInnerOuterConeCosines.w, 1e-3f );
		Assert.AreEqual( new Vector3( 1, 0, 0 ), new Vector3( packed.Row0.x, packed.Row1.x, packed.Row2.x ) );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// A DirectionalLight's cascade configuration, sky color and shadow bias/hardness survive
	/// a serialize/deserialize round trip and the cascade count is applied to the recreated
	/// scene object.
	/// </summary>
	[TestMethod]
	public void DirectionalLightSerializationRoundTrip()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var light = go.Components.Create<DirectionalLight>();
		light.LightColor = Color.White;
		light.SkyColor = Color.Blue;
		light.ShadowCascadeCount = 2;
		light.ShadowCascadeSplitRatio = 0.5f;
		light.ShadowBias = 0.25f;
		light.ShadowHardness = 0.75f;

		var clone = SerializeRoundTrip( scene, go );
		var loaded = clone.Components.Get<DirectionalLight>();

		Assert.IsNotNull( loaded, "Deserialized GameObject should have a DirectionalLight" );
		Assert.AreEqual( Color.White, loaded.LightColor );
		Assert.AreEqual( Color.Blue, loaded.SkyColor );
		Assert.AreEqual( 2, loaded.ShadowCascadeCount );
		Assert.AreEqual( 0.5f, loaded.ShadowCascadeSplitRatio );
		Assert.AreEqual( 0.25f, loaded.ShadowBias );
		Assert.AreEqual( 0.75f, loaded.ShadowHardness );

		var so = FindSceneObjectFor<SceneDirectionalLight>( scene, loaded );
		Assert.IsNotNull( so );
		Assert.AreEqual( 2, so.ShadowCascadeCount );

		clone.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// AmbientLight is a plain state component: it defaults to gray, holds its color through
	/// enable/disable cycles, and the color survives a serialize/deserialize round trip.
	/// </summary>
	[TestMethod]
	public void AmbientLightDefaultsAndRoundTrip()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var ambient = go.Components.Create<AmbientLight>();

		Assert.AreEqual( Color.Gray, ambient.Color, "Ambient color should default to gray" );

		ambient.Color = new Color( 0.25f, 0.0f, 0.5f );

		ambient.Enabled = false;
		ambient.Enabled = true;

		Assert.AreEqual( new Color( 0.25f, 0.0f, 0.5f ), ambient.Color, "Color should survive an enable cycle" );

		var clone = SerializeRoundTrip( scene, go );
		var loaded = clone.Components.Get<AmbientLight>();

		Assert.IsNotNull( loaded, "Deserialized GameObject should have an AmbientLight" );
		Assert.AreEqual( new Color( 0.25f, 0.0f, 0.5f ), loaded.Color );

		clone.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Enabling an EnvmapProbe creates a SceneCubemap in the scene world, disabling removes
	/// it again, and repeated enable/disable cycles never leak cubemap scene objects.
	/// </summary>
	[TestMethod]
	public void EnvmapProbeLifecycle()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var baseline = scene.SceneWorld.SceneObjects.OfType<SceneCubemap>().Count();

		var go = scene.CreateObject();
		var probe = go.Components.Create<EnvmapProbe>();

		Assert.AreEqual( baseline + 1, scene.SceneWorld.SceneObjects.OfType<SceneCubemap>().Count(), "Enabling should create one SceneCubemap" );

		for ( int i = 0; i < 3; i++ )
		{
			probe.Enabled = false;
			Assert.AreEqual( baseline, scene.SceneWorld.SceneObjects.OfType<SceneCubemap>().Count(), $"Iteration {i}: disabling should remove the SceneCubemap" );

			probe.Enabled = true;
			Assert.AreEqual( baseline + 1, scene.SceneWorld.SceneObjects.OfType<SceneCubemap>().Count(), $"Iteration {i}: re-enabling should create exactly one SceneCubemap" );
		}

		go.Destroy();
		scene.ProcessDeletes();

		Assert.AreEqual( baseline, scene.SceneWorld.SceneObjects.OfType<SceneCubemap>().Count(), "Destroying the GameObject should remove the SceneCubemap" );
	}

	[TestMethod]
	[DataRow( EnvmapProbe.EnvmapProbeMode.Baked )]
	[DataRow( EnvmapProbe.EnvmapProbeMode.CustomTexture )]
	public void RuntimeCaptureClearsDirtyPrebuiltProbe( EnvmapProbe.EnvmapProbeMode mode )
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		var probe = scene.CreateObject().Components.Create<EnvmapProbe>();
		probe.Mode = mode;
		probe.Dirty = true;
		probe.RenderCubemap();
		Assert.IsFalse( probe.Dirty );
	}

	/// <summary>
	/// Property setters on a live EnvmapProbe (tint, feathering, priority, projection mode and
	/// bounds) write through to the SceneCubemap. In the default Baked mode the projection
	/// bounds are passed through unmodified.
	/// </summary>
	[TestMethod]
	public void EnvmapProbeSettersPropagate()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var probe = go.Components.Create<EnvmapProbe>();
		var so = scene.SceneWorld.SceneObjects.OfType<SceneCubemap>().Single();

		probe.TintColor = new Color( 0.5f, 0.25f, 0.125f );
		probe.Feathering = 4.0f;
		probe.Priority = 7;
		Assert.IsTrue( so.ContactHardening, "hardened by default" );
		probe.Projection = SceneCubemap.ProjectionMode.Box;
		probe.ContactHardening = false;

		var bounds = new BBox( new Vector3( -64, -32, -16 ), new Vector3( 64, 32, 16 ) );
		probe.Bounds = bounds;

		Assert.AreEqual( 0.5f, so.TintColor.r, 0.001f );
		Assert.AreEqual( 0.25f, so.TintColor.g, 0.001f );
		Assert.AreEqual( 0.125f, so.TintColor.b, 0.001f );
		Assert.AreEqual( 4.0f, so.Feathering, 0.001f );
		Assert.AreEqual( 7, so.Priority );
		Assert.AreEqual( SceneCubemap.ProjectionMode.Box, so.Projection );
		Assert.IsFalse( so.ContactHardening );
		Assert.AreEqual( bounds.Mins, so.ProjectionBounds.Mins );
		Assert.AreEqual( bounds.Maxs, so.ProjectionBounds.Maxs );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// A probe made in code is Box, as every probe was drawn before projection was honoured (Shader Graph's preview makes one
	/// and leaves it). A probe saved before that (component version 1) loads as Box whatever it said, however it was spelt,
	/// through the component's upgrader, and its scene object is Box too.
	/// </summary>
	[TestMethod]
	public void EnvmapProbeProjectionStaysBoxForExistingContent()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var made = scene.CreateObject().Components.Create<EnvmapProbe>();
		Assert.AreEqual( SceneCubemap.ProjectionMode.Box, made.Projection, "a probe made in code" );

		foreach ( var saved in new System.Text.Json.Nodes.JsonNode[] { "Sphere", "sphere", "0", 0 } )
		{
			var go = scene.CreateObject();
			var probe = go.Components.Create<EnvmapProbe>();
			probe.Projection = SceneCubemap.ProjectionMode.Sphere;
			var json = Json.ParseToJsonObject( go.Serialize().ToJsonString() );
			go.Destroy();
			scene.ProcessDeletes();

			var component = json["Components"].AsArray().Select( c => c.AsObject() ).Single( c => ((string)c["__type"]).EndsWith( "EnvmapProbe" ) );
			component["__version"] = 1;
			component["Projection"] = saved.DeepClone();
			SceneUtility.MakeIdGuidsUnique( json );

			var clone = new GameObject( false );
			clone.Deserialize( json );
			clone.Enabled = true;
			var loaded = clone.Components.Get<EnvmapProbe>();
			Assert.AreEqual( SceneCubemap.ProjectionMode.Box, loaded.Projection, $"saved as {saved.ToJsonString()}" );
			clone.Destroy();
			scene.ProcessDeletes();
		}
	}

	/// <summary>
	/// An EnvmapProbe configured while disabled keeps all its state through a serialize/
	/// deserialize round trip - including the disabled component state - and can then be
	/// enabled safely with a CustomTexture mode and no texture assigned.
	/// </summary>
	[TestMethod]
	public void EnvmapProbeSerializationRoundTrip()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var baseline = scene.SceneWorld.SceneObjects.OfType<SceneCubemap>().Count();

		var go = scene.CreateObject();
		var probe = go.Components.Create<EnvmapProbe>( false );

		probe.Mode = EnvmapProbe.EnvmapProbeMode.CustomTexture;
		probe.Projection = SceneCubemap.ProjectionMode.Box;
		probe.Bounds = BBox.FromPositionAndSize( 0, 256 );
		probe.TintColor = Color.Red;
		probe.Feathering = 2.0f;
		probe.Priority = 3;
		probe.ZNear = 8.0f;
		probe.ZFar = 2048.0f;
		probe.MaxDistance = 256.0f;
		probe.UpdateStrategy = EnvmapProbe.CubemapDynamicUpdate.TimeInterval;
		probe.DelayBetweenUpdates = 0.5f;
		probe.FrameInterval = 7;

		var clone = SerializeRoundTrip( scene, go );
		var loaded = clone.Components.Get<EnvmapProbe>( true );

		Assert.IsNotNull( loaded, "Deserialized GameObject should have an EnvmapProbe" );
		Assert.IsFalse( loaded.Enabled, "Disabled component state should survive the round trip" );
		Assert.AreEqual( EnvmapProbe.EnvmapProbeMode.CustomTexture, loaded.Mode );
		Assert.AreEqual( SceneCubemap.ProjectionMode.Box, loaded.Projection );
		Assert.AreEqual( BBox.FromPositionAndSize( 0, 256 ), loaded.Bounds );
		Assert.AreEqual( Color.Red, loaded.TintColor );
		Assert.AreEqual( 2.0f, loaded.Feathering );
		Assert.AreEqual( 3, loaded.Priority );
		Assert.AreEqual( 8.0f, loaded.ZNear );
		Assert.AreEqual( 2048.0f, loaded.ZFar );
		Assert.AreEqual( 256.0f, loaded.MaxDistance );
		Assert.AreEqual( EnvmapProbe.CubemapDynamicUpdate.TimeInterval, loaded.UpdateStrategy );
		Assert.AreEqual( 0.5f, loaded.DelayBetweenUpdates );
		Assert.AreEqual( 7, loaded.FrameInterval );
		Assert.IsNull( loaded.Texture, "No custom texture was assigned" );

		loaded.Enabled = true;

		Assert.AreEqual( baseline + 1, scene.SceneWorld.SceneObjects.OfType<SceneCubemap>().Count(), "Enabling the deserialized probe should create its SceneCubemap" );

		clone.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// IndirectLightVolume's probe grid math is pure component state: counts derive from
	/// bounds size and density (ceil(size * density / 1024) + 1), clamped to 4..128 per axis,
	/// and spacing splits the bounds evenly between probes.
	/// </summary>
	[TestMethod]
	public void IndirectLightVolumeProbeGrid()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var volume = go.Components.Create<IndirectLightVolume>( false );

		Assert.AreEqual( BBox.FromPositionAndSize( Vector3.Zero, new Vector3( 512.0f ) ), volume.Bounds );
		Assert.AreEqual( 8, volume.ProbeDensity );
		Assert.AreEqual( 10.0f, volume.NormalBias );
		Assert.AreEqual( 20.0f, volume.ViewBias );
		Assert.AreEqual( 0, volume.BakeVersion, "Unversioned probe data must use legacy visibility" );
		Assert.AreEqual( IndirectLightVolume.InsideGeometryBehavior.Relocate, volume.InsideGeometry );

		Assert.AreEqual( new Vector3Int( 5, 5, 5 ), volume.ProbeCounts, "512 units at density 8 should give 5 probes per axis" );
		Assert.AreEqual( new Vector3( 128, 128, 128 ), volume.ComputeSpacing( volume.ProbeCounts ), "5 probes across 512 units should be 128 apart" );

		volume.Bounds = BBox.FromPositionAndSize( Vector3.Zero, new Vector3( 1024.0f ) );
		Assert.AreEqual( new Vector3Int( 9, 9, 9 ), volume.ProbeCounts );

		volume.Bounds = BBox.FromPositionAndSize( Vector3.Zero, new Vector3( 16.0f ) );
		Assert.AreEqual( new Vector3Int( 4, 4, 4 ), volume.ProbeCounts, "Probe counts should clamp to a minimum of 4 per axis" );

		volume.Bounds = BBox.FromPositionAndSize( Vector3.Zero, new Vector3( 100000.0f ) );
		Assert.AreEqual( new Vector3Int( 128, 128, 128 ), volume.ProbeCounts, "Probe counts should clamp to a maximum of 128 per axis" );

		volume.Bounds = BBox.FromPositionAndSize( Vector3.Zero, new Vector3( 512.0f ) );
		volume.ProbeDensity = 15;
		Assert.AreEqual( new Vector3Int( 9, 9, 9 ), volume.ProbeCounts, "Raising density should raise the probe count" );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Probe settings expose descriptions and runtime control titles to the inspector.
	/// </summary>
	[TestMethod]
	public void IndirectLightVolumeInspectorDescriptions()
	{
		foreach ( var name in new[]
		{
			nameof( IndirectLightVolume.Bounds ), nameof( IndirectLightVolume.ProbeDensity ),
			nameof( IndirectLightVolume.NormalBias ), nameof( IndirectLightVolume.ViewBias ),
			nameof( IndirectLightVolume.RuntimeContrast ), nameof( IndirectLightVolume.RuntimeSaturation ),
			nameof( IndirectLightVolume.RuntimeIntensity ), nameof( IndirectLightVolume.RuntimeTint ), nameof( IndirectLightVolume.BlendDistance ),
			nameof( IndirectLightVolume.RenderExcludeTags ), nameof( IndirectLightVolume.InsideGeometry )
		} )
		{
			var info = DisplayInfo.ForMember( typeof( IndirectLightVolume ).GetProperty( name ) );
			Assert.IsFalse( string.IsNullOrWhiteSpace( info.Description ), $"{name} needs an inspector description" );
		}

		Assert.AreEqual( "Contrast", DisplayInfo.ForMember( typeof( IndirectLightVolume ).GetProperty( nameof( IndirectLightVolume.RuntimeContrast ) ) ).Name );
		Assert.AreEqual( "Saturation", DisplayInfo.ForMember( typeof( IndirectLightVolume ).GetProperty( nameof( IndirectLightVolume.RuntimeSaturation ) ) ).Name );
	}

	/// <summary>
	/// An IndirectLightVolume with no baked data can be enabled, ticked, disabled and
	/// re-enabled repeatedly without creating textures or probe data, and the probe grid
	/// helpers behave: no probe data exists and probe zero sits at the bounds minimum.
	/// </summary>
	[TestMethod]
	public void IndirectLightVolumeEnableDisableSafety()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var volume = go.Components.Create<IndirectLightVolume>();

		for ( int i = 0; i < 3; i++ )
		{
			for ( int t = 0; t < 5; t++ )
			{
				scene.GameTick();
			}

			volume.Enabled = false;
			scene.GameTick();
			volume.Enabled = true;
		}

		Assert.IsTrue( volume.IsValid(), "Volume should survive repeated enable/disable cycles" );
		Assert.IsNull( volume.IrradianceTexture, "No irradiance texture should exist without a bake" );
		Assert.IsNull( volume.DistanceTexture, "No distance texture should exist without a bake" );
		Assert.IsNull( volume.RelocationTexture, "No relocation texture should exist without a bake" );

		Assert.IsNull( volume.GetProbe( new Vector3Int( 0, 0, 0 ) ), "No probe data should exist before relocation or baking" );
		Assert.AreEqual( volume.Bounds.Mins, volume.GetProbeWorldPosition( new Vector3Int( 0, 0, 0 ) ), "Probe zero should sit at the bounds minimum for an origin GameObject" );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// An IndirectLightVolume's bounds, density, bias, runtime adjustments and inside-geometry behavior
	/// survive a serialize/deserialize round trip; the baked texture slots stay empty.
	/// </summary>
	[TestMethod]
	public void IndirectLightVolumeSerializationRoundTrip()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var volume = go.Components.Create<IndirectLightVolume>();

		var bounds = BBox.FromPositionAndSize( new Vector3( 0, 0, 128 ), new Vector3( 256.0f ) );
		volume.Bounds = bounds;
		volume.ProbeDensity = 12;
		volume.NormalBias = 10.0f;
		volume.RuntimeContrast = 1.25f;
		volume.RuntimeSaturation = 0.5f;
		volume.RuntimeIntensity = 2.0f;
		volume.RuntimeTint = new Color( 0.2f, 0.5f, 0.8f );
		volume.BlendDistance = 64.0f;
		volume.InsideGeometry = IndirectLightVolume.InsideGeometryBehavior.Deactivate;
		volume.BakeVersion = 1;

		var clone = SerializeRoundTrip( scene, go );
		var loaded = clone.Components.Get<IndirectLightVolume>();

		Assert.IsNotNull( loaded, "Deserialized GameObject should have an IndirectLightVolume" );
		Assert.AreEqual( bounds, loaded.Bounds );
		Assert.AreEqual( 12, loaded.ProbeDensity );
		Assert.AreEqual( 10.0f, loaded.NormalBias );
		Assert.AreEqual( 1.25f, loaded.RuntimeContrast );
		Assert.AreEqual( 0.5f, loaded.RuntimeSaturation );
		Assert.AreEqual( 2.0f, loaded.RuntimeIntensity );
		Assert.AreEqual( new Color( 0.2f, 0.5f, 0.8f ), loaded.RuntimeTint );
		Assert.AreEqual( 64.0f, loaded.BlendDistance );
		Assert.AreEqual( IndirectLightVolume.InsideGeometryBehavior.Deactivate, loaded.InsideGeometry );
		Assert.AreEqual( 1, loaded.BakeVersion );
		Assert.IsNull( loaded.IrradianceTexture );
		Assert.IsNull( loaded.DistanceTexture );
		Assert.IsNull( loaded.RelocationTexture );

		clone.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Scenes saved before probe encoding was versioned must keep the legacy sampling path.
	/// </summary>
	[TestMethod]
	public void IndirectLightVolumeLegacyBakeVersion()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		go.Components.Create<IndirectLightVolume>().BakeVersion = 1;
		var json = go.Serialize();
		var legacy = json["Components"].AsArray()[0].AsObject();
		legacy.Remove( "BakeVersion" );
		legacy.Remove( "__version" );
		legacy.Remove( "RuntimeContrast" );
		legacy.Remove( "RuntimeSaturation" );
		legacy.Remove( "RuntimeIntensity" );
		legacy.Remove( "RuntimeTint" );
		legacy.Remove( "BlendDistance" );
		legacy["Contrast"] = 1.5f;

		go.Destroy();
		scene.ProcessDeletes();
		SceneUtility.MakeIdGuidsUnique( json );

		var clone = new GameObject( false );
		clone.Deserialize( json );

		Assert.AreEqual( 0, clone.Components.Get<IndirectLightVolume>().BakeVersion );
		Assert.AreEqual( 1.0f, clone.Components.Get<IndirectLightVolume>().RuntimeContrast );
		Assert.AreEqual( 1.0f, clone.Components.Get<IndirectLightVolume>().RuntimeSaturation );
		Assert.AreEqual( 1.0f, clone.Components.Get<IndirectLightVolume>().RuntimeIntensity );
		Assert.AreEqual( Color.White, clone.Components.Get<IndirectLightVolume>().RuntimeTint );
		Assert.AreEqual( 0.0f, clone.Components.Get<IndirectLightVolume>().BlendDistance );

		clone.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// New volumes use the improved biases, while old scenes retain omitted defaults and authored values.
	/// </summary>
	[TestMethod]
	[DataRow( 0 )]
	[DataRow( 1 )]
	public void IndirectLightVolumeLegacyBiasDefaults( int version )
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		var go = scene.CreateObject();
		var volume = go.Components.Create<IndirectLightVolume>( false );
		Assert.AreEqual( 10.0f, volume.NormalBias );
		Assert.AreEqual( 20.0f, volume.ViewBias );

		var legacy = volume.Serialize().AsObject();
		legacy["__version"] = version;
		legacy.Remove( "NormalBias" );
		legacy.Remove( "ViewBias" );
		volume.DeserializeImmediately( legacy );
		Assert.AreEqual( 5.0f, volume.NormalBias );
		Assert.AreEqual( 5.0f, volume.ViewBias );

		legacy["NormalBias"] = 50.0f;
		legacy["ViewBias"] = 21.0f;
		legacy["__version"] = version;
		volume.DeserializeImmediately( legacy );
		Assert.AreEqual( 50.0f, volume.NormalBias );
		Assert.AreEqual( 21.0f, volume.ViewBias );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Applying legacy data to an existing volume must reset its previous bake encoding.
	/// </summary>
	[TestMethod]
	public void IndirectLightVolumeLegacyBakeVersionRefresh()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var volume = go.Components.Create<IndirectLightVolume>();
		var legacy = volume.Serialize().AsObject();
		legacy.Remove( "BakeVersion" );
		legacy.Remove( "__version" );

		volume.BakeVersion = 1;
		volume.DeserializeImmediately( legacy );

		Assert.AreEqual( 0, volume.BakeVersion );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// A volume texture reloaded in place, as the editor hotloads a new bake's files, moves to another bindless slot without
	/// a property changing: the uploaded volume must follow it.
	/// </summary>
	[TestMethod]
	public void IndirectLightVolumeFollowsReloadedTextures()
	{
		TestGraphics.Require();
		var scene = new Scene();
		using var sceneScope = scene.Push();
		using var irradiance = Texture.CreateVolume( 1, 1, 1 ).Finish();
		using var distance = Texture.CreateVolume( 1, 1, 1 ).Finish();
		using var relocation = Texture.CreateVolume( 1, 1, 1 ).Finish();
		var go = scene.CreateObject();
		var volume = go.Components.Create<IndirectLightVolume>();
		volume.IrradianceTexture = irradiance;
		volume.DistanceTexture = distance;
		volume.RelocationTexture = relocation;
		scene.GameTick();

		var system = scene.GetSystem<DDGIVolumeSystem>();
		var bufferField = typeof( DDGIVolumeSystem ).GetField( "GpuBuffer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic );
		int Uploaded()
		{
			var data = new IndirectLightVolume.DDGIVolumeGpuData[1];
			((GpuBuffer<IndirectLightVolume.DDGIVolumeGpuData>)bufferField.GetValue( system )).GetData( data.AsSpan() );
			return data[0].IrradianceTextureIndex;
		}

		var before = irradiance.Index;
		Assert.AreEqual( before, Uploaded() );

		irradiance.RefreshNativeDescription();
		using var other = Texture.CreateVolume( 1, 1, 1 ).Finish();
		_ = other.Index; // Takes the old slot if it's free already
		Assert.AreNotEqual( before, irradiance.Index, "The reload should have moved the texture for this test to mean anything" );

		scene.GameTick();
		Assert.AreEqual( irradiance.Index, Uploaded() );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// GPU grid transforms must match capture positions, including world-space relocation
	/// offsets on rotated and nonuniformly scaled volumes.
	/// </summary>
	[TestMethod]
	public void IndirectLightVolumeCaptureTransforms()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		using var texture = Texture.CreateVolume( 1, 1, 1 ).Finish();
		var go = scene.CreateObject();
		var volume = go.Components.Create<IndirectLightVolume>( false );
		volume.IrradianceTexture = texture;
		volume.DistanceTexture = texture;
		volume.RelocationTexture = texture;
		volume.BakeVersion = 1;
		var counts = volume.ProbeCounts;
		volume.Probes = Enumerable.Range( 0, counts.x * counts.y * counts.z )
			.Select( _ => new IndirectLightVolume.Probe { Offset = new Vector3( 7, -3, 11 ) } ).ToArray();

		foreach ( var transform in new[]
		{
			new Transform( new Vector3( 100, -50, 25 ), Rotation.Identity, 1 ),
			new Transform( new Vector3( 100, -50, 25 ), Rotation.From( 20, 90, 10 ), 1 ),
			new Transform( new Vector3( 100, -50, 25 ), Rotation.From( 20, 90, 10 ), new Vector3( 2, 0.5f, 3 ) )
		} )
		{
			go.WorldTransform = transform;
			Assert.IsTrue( volume.BuildData( out var data ) );
			var index = new Vector3Int( 1, 2, 3 );
			var local = volume.GetProbeLocalPosition( index );
			var world = data.ProbeToWorldTransform.Transform( local );
			Assert.IsTrue( world.Distance( volume.GetProbeWorldPosition( index ) ) < 0.001f );
			Assert.IsTrue( data.Transform.Transform( world ).Distance( local ) < 0.001f );
			Assert.IsTrue( (world + volume.GetProbe( index ).Offset).Distance( volume.GetRelocatedProbeWorldPosition( index ) ) < 0.001f );
		}

		Assert.AreEqual( 160, System.Runtime.InteropServices.Marshal.OffsetOf<IndirectLightVolume.DDGIVolumeGpuData>( nameof( IndirectLightVolume.DDGIVolumeGpuData.ProbeToWorldTransform ) ).ToInt32() );
		Assert.AreEqual( 228, System.Runtime.InteropServices.Marshal.OffsetOf<IndirectLightVolume.DDGIVolumeGpuData>( nameof( IndirectLightVolume.DDGIVolumeGpuData.RuntimeContrast ) ).ToInt32() );
		Assert.AreEqual( 232, System.Runtime.InteropServices.Marshal.OffsetOf<IndirectLightVolume.DDGIVolumeGpuData>( nameof( IndirectLightVolume.DDGIVolumeGpuData.RuntimeSaturation ) ).ToInt32() );
		Assert.AreEqual( 236, System.Runtime.InteropServices.Marshal.OffsetOf<IndirectLightVolume.DDGIVolumeGpuData>( nameof( IndirectLightVolume.DDGIVolumeGpuData.RuntimeIntensity ) ).ToInt32() );
		Assert.AreEqual( 240, System.Runtime.InteropServices.Marshal.OffsetOf<IndirectLightVolume.DDGIVolumeGpuData>( nameof( IndirectLightVolume.DDGIVolumeGpuData.RuntimeTint ) ).ToInt32() );
		Assert.AreEqual( 252, System.Runtime.InteropServices.Marshal.OffsetOf<IndirectLightVolume.DDGIVolumeGpuData>( nameof( IndirectLightVolume.DDGIVolumeGpuData.BlendDistance ) ).ToInt32() );
		Assert.AreEqual( 256, System.Runtime.InteropServices.Marshal.SizeOf<IndirectLightVolume.DDGIVolumeGpuData>() );
		volume.RuntimeContrast = 1.5f;
		volume.RuntimeSaturation = 0.0f;
		volume.RuntimeIntensity = 2.0f;
		volume.RuntimeTint = new Color( 0.25f, 0.5f, 1.0f, 0.0f );
		volume.BlendDistance = 32.0f;
		Assert.IsTrue( volume.BuildData( out var display ) );
		Assert.AreEqual( 1.5f, display.RuntimeContrast );
		Assert.AreEqual( 0.0f, display.RuntimeSaturation );
		Assert.AreEqual( 2.0f, display.RuntimeIntensity );
		Assert.AreEqual( new Vector3( 0.25f, 0.5f, 1.0f ), display.RuntimeTint );
		Assert.AreEqual( 32.0f, display.BlendDistance );
		Assert.IsTrue( volume.BuildData( out var capture, applyAdjustments: false ) );
		Assert.AreEqual( 1.0f, capture.RuntimeContrast );
		Assert.AreEqual( 1.0f, capture.RuntimeSaturation );
		Assert.AreEqual( 1.0f, capture.RuntimeIntensity );
		Assert.AreEqual( Vector3.One, capture.RuntimeTint );
		Assert.AreEqual( 0.0f, capture.BlendDistance );

		volume.RuntimeIntensity = -1.0f;
		volume.BlendDistance = -32.0f;
		Assert.IsTrue( volume.BuildData( out var clamped ) );
		Assert.AreEqual( 0.0f, clamped.RuntimeIntensity );
		Assert.AreEqual( 0.0f, clamped.BlendDistance );
		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// An area light's picture without mips is read from a copy with them, down to the last whatever its shape, that follows
	/// what's written to it. One with mips is read itself.
	/// </summary>
	[TestMethod]
	public void AreaLightPictureHasMips()
	{
		TestGraphics.Require();

		var scene = new Scene();
		using var sceneScope = scene.Push();
		var light = scene.CreateObject().Components.Create<AreaLight>();

		using var wide = Texture.Create( 64, 16 ).Finish();
		foreach ( var color in new[] { Color32.White, new Color32( 0, 255, 0 ) } )
		{
			wide.Update( Enumerable.Repeat( color, 64 * 16 ).ToArray() );
			light.Texture = wide;
			light.OnPreRenderInternal();

			var picture = light.SceneObject.LightCookie;
			Assert.AreNotSame( wide, picture );
			Assert.AreEqual( 7, picture.Mips );
			Assert.AreEqual( color, picture.GetPixels( picture.Mips - 1 )[0] );
		}

		using var mipped = Texture.Create( 64, 64 ).WithMips( 7 ).Finish();
		light.Texture = mipped;
		Assert.AreSame( mipped, light.SceneObject.LightCookie );

		light.Texture = null;
		Assert.IsNull( light.SceneObject.LightCookie );
		scene.Destroy();
	}

	const int LightFlagsMixedShadows = 16; // LIGHTTYPE_FLAGS_MIXED_SHADOWS
	const int LightFlagsBaked = 32;        // LIGHTTYPE_FLAGS_BAKED

	static int MapLightFlags( Scene scene, int directLight )
	{
		var go = scene.CreateObject();
		var light = go.Components.Create<PointLight>( false );
		light.Shadows = true;
		light.LegacyData = new Light.LegacyLightData { DirectLight = directLight };
		light.Enabled = true;

		return (int)FindSceneObjectFor<ScenePointLight>( scene, light ).Description.Flags;
	}

	/// <summary>
	/// Hammer's direct light modes map onto the native light flags. Baked must not get MIXED_SHADOWS
	/// - that's what makes the lightbinner allocate each baked map light a realtime shadow map.
	/// </summary>
	[TestMethod]
	public void MapLightDirectLightModeFlags()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var dynamic = MapLightFlags( scene, 2 );  // HAMMER_DIRECT_LIGHT_DYNAMIC
		var baked = MapLightFlags( scene, 1 );    // HAMMER_DIRECT_LIGHT_BAKED
		var stationary = MapLightFlags( scene, 3 ); // HAMMER_DIRECT_LIGHT_STATIONARY

		Assert.AreEqual( 0, dynamic & LightFlagsBaked, "Dynamic lights aren't baked" );
		Assert.AreEqual( 0, dynamic & LightFlagsMixedShadows, "Dynamic lights shadow everything, not mixed" );

		Assert.AreNotEqual( 0, baked & LightFlagsBaked, "Baked lights should be flagged baked" );
		Assert.AreEqual( 0, baked & LightFlagsMixedShadows, "Baked lights must not get a realtime shadow map" );

		Assert.AreNotEqual( 0, stationary & LightFlagsBaked, "Stationary lights should be flagged baked" );
		Assert.AreNotEqual( 0, stationary & LightFlagsMixedShadows, "Stationary lights shadow dynamic objects in realtime" );
	}
}
