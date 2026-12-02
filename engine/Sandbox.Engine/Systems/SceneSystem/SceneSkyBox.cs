using System;

namespace Sandbox;

/// <summary>
/// Renders a skybox within a <see cref="SceneWorld"/>.
/// </summary>
public class SceneSkyBox : SceneObject
{
	public enum FogType
	{
		None,
		Distance,
		Angular
	}

	public struct FogParamInfo
	{
		public FogType FogType;
		public float FogMinStart;
		public float FogMinEnd;
		public float FogMaxStart;
		public float FogMaxEnd;
	}

	public struct SkyLightInfo
	{
		public Vector3 LightColor;
		public Vector3 LightDirection;
	}

	Material material;
	Vector3 skyTint;
	FogParamInfo fogParams;

	internal SceneSkyBox() { }
	public SceneSkyBox( SceneWorld world, Material skyMaterial )
	{
		Assert.NotNull( skyMaterial );
		Assert.IsValid( world );

		material = skyMaterial;
		skyTint = Vector3.One;

		// Native's defaults (CSceneSkyBoxObject)
		fogParams = new FogParamInfo { FogType = FogType.Distance, FogMinStart = -25, FogMinEnd = -35, FogMaxStart = 25, FogMaxEnd = 35 };

		MakeManaged( world, null, SceneCustomObject.ManagedFlags );
		KeepFixedBounds( false );
		AddToSkies();

		ChangeFlags( Rendering.SceneObjectFlags.None, ~InternalFlags );
	}

	void AddToSkies()
	{
		lock ( World.Skies )
		{
			World.Skies.Add( this );
		}
	}

	internal override void Destroyed()
	{
		lock ( World.Skies )
		{
			World.Skies.Remove( this );
		}

		base.Destroyed();
	}

	/// <summary>
	/// The skybox material. Typically it should use the "Sky" shader.
	/// </summary>
	public Material SkyMaterial
	{
		set
		{
			material = value;
			NotifyChanged( Rendering.SceneObjectChange.Settings );
		}
	}

	/// <summary>
	/// The sky material.
	/// </summary>
	internal Material Material => !this.IsValid() ? null : material;

	/// <summary>
	/// Skybox color tint.
	/// </summary>
	public Color SkyTint
	{
		get => skyTint;
		set
		{
			skyTint = value;
			NotifyChanged( Rendering.SceneObjectChange.Settings );
		}
	}

	/// <summary>
	/// Controls the skybox specific fog.
	/// </summary>
	public FogParamInfo FogParams
	{
		get => fogParams;
		set
		{
			fogParams = value;
			NotifyChanged( Rendering.SceneObjectChange.Settings );
		}
	}

	[Obsolete]
	public void SetSkyLighting( Vector3 ConstantSkyLight )
	{
	}
}
