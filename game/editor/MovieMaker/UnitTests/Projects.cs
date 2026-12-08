namespace Editor.MovieMaker.Test;

[TestClass]
public class Projects
{
	/// <summary>
	/// A movie's icon and colour are saved, so they show up when it's imported into another movie.
	/// </summary>
	[TestMethod]
	public void IconAndColorSaved()
	{
		var project = new MovieProject { Icon = "videocam", Color = new Color( 0.25f, 0.5f, 0.75f ) };

		var json = project.Serialize();

		Assert.AreEqual( "videocam", json[nameof( MovieProject.Icon )]?.GetValue<string>() );
		Assert.IsNotNull( json[nameof( MovieProject.Color )] );

		var restored = new MovieProject();
		restored.Deserialize( json );

		Assert.AreEqual( "videocam", restored.Icon );
		Assert.AreEqual( project.Color, restored.Color );
	}

	/// <summary>
	/// Light backgrounds get dark text, dark backgrounds get the theme's text colour.
	/// </summary>
	[TestMethod]
	public void ReadableTextColor()
	{
		Assert.AreEqual( Color.Black, Color.White.ReadableTextColor() );
		Assert.AreEqual( Color.Black, Color.Yellow.ReadableTextColor() );
		Assert.AreEqual( Theme.TextControl, new Color( 0.1f, 0.1f, 0.2f ).ReadableTextColor() );
	}
}
