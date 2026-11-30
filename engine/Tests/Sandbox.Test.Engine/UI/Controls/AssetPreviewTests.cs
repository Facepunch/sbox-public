using Sandbox.UI;

namespace UITests.Controls;

/// <summary>
/// Covers resource preview discovery, replacement and clearing.
/// </summary>
[TestClass]
[DoNotParallelize]
public class AssetPreviewTests
{
	class SampleAsset : GameResource;
	sealed class DerivedAsset : SampleAsset;

	[AssetPreviewFor( typeof( SampleAsset ) )]
	sealed class SamplePreview : Panel
	{
		internal SampleAsset Asset { get; }

		/// <summary>
		/// Records the asset passed by the host.
		/// </summary>
		public SamplePreview( SampleAsset asset ) => Asset = asset;
	}

	/// <summary>
	/// Built-in and addon preview panels are discovered by resource type. Switching to
	/// an unsupported or empty selection releases the old panel and keeps the asset alive.
	/// </summary>
	[TestMethod]
	public void DiscoversAndReplacesPreviewPanels()
	{
		ThreadSafe.MarkMainThread();
		Assert.AreEqual( typeof( TexturePreview ), AssetPreviewPanel.FindHandler( typeof( Texture ) ).TargetType );
		Assert.AreEqual( typeof( ModelPreview ), AssetPreviewPanel.FindHandler( typeof( Model ) ).TargetType );

		var asset = new DerivedAsset();
		var host = new AssetPreviewPanel();
		try
		{
			host.Asset = asset;
			var child = host.Children.OfType<SamplePreview>().Single();
			Assert.AreSame( asset, child.Asset );
			host.Asset = asset;
			Assert.AreSame( child, host.Children.OfType<SamplePreview>().Single() );

			host.Asset = new PrefabFile();
			Assert.IsTrue( child.IsDeleting );
			Assert.IsTrue( asset.IsValid );
			string Message() => host.Children.OfType<Label>().Single( l => l.HasClass( "asset-message" ) ).Text;
			Assert.AreEqual( "No preview available", Message() );

			host.Asset = null;
			Assert.AreEqual( "No asset selected", Message() );
		}
		finally
		{
			host.Delete( true );
		}
	}
}
