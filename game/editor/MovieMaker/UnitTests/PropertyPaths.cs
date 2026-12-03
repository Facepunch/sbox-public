namespace Editor.MovieMaker.Test;

[TestClass]
public class PropertyPaths
{
	/// <summary>
	/// Ordinary property paths are split one name at a time.
	/// </summary>
	[TestMethod]
	public void PopNameSplitsOnPeriods()
	{
		var path = "LocalPosition.x";

		Assert.AreEqual( "LocalPosition", PropertyPath.PopName( typeof( GameObject ), ref path ) );
		Assert.AreEqual( "x", path );

		Assert.AreEqual( "x", PropertyPath.PopName( typeof( Vector3 ), ref path ) );
		Assert.AreEqual( "", path );
	}

	/// <summary>
	/// AnimGraph 2 parameter names can contain periods, so inside <see cref="Sandbox.Animation.GraphParameters"/>
	/// the rest of the path is one name.
	/// </summary>
	[TestMethod]
	public void PopNameKeepsGraphParameterPeriods()
	{
		var path = "Animation.Parameters.aim.eyes";

		Assert.AreEqual( "Animation", PropertyPath.PopName( typeof( SkinnedModelRenderer ), ref path ) );
		Assert.AreEqual( "Parameters", PropertyPath.PopName( typeof( Sandbox.Animation.AnimationAccessor ), ref path ) );
		Assert.AreEqual( "aim.eyes", PropertyPath.PopName( typeof( Sandbox.Animation.GraphParameters ), ref path ) );
		Assert.AreEqual( "", path );
	}

	/// <summary>
	/// Legacy anim graph parameter names can also contain periods.
	/// </summary>
	[TestMethod]
	public void PopNameKeepsLegacyParameterPeriods()
	{
		var path = "Parameters.aim.eyes";

		Assert.AreEqual( "Parameters", PropertyPath.PopName( typeof( SkinnedModelRenderer ), ref path ) );

#pragma warning disable CS0618
		Assert.AreEqual( "aim.eyes", PropertyPath.PopName( typeof( SkinnedModelRenderer.ParameterAccessor ), ref path ) );
#pragma warning restore CS0618

		Assert.AreEqual( "", path );
	}
}
