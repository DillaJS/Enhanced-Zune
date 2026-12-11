using Microsoft.Iris;
using ZuneRestoration;
namespace EnhancedZune.VideoInfo {
 internal static class FinderPosterQuality {
  internal static Image Create(string cachedFileUri,int basicWidth,int basicHeight){
   return new Image(NativePosterSource.ForNative(cachedFileUri),ArtworkSettings.DecodePixels(basicWidth,500),ArtworkSettings.DecodePixels(basicHeight,750));
  }
 }
}
