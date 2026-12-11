using System;
namespace EnhancedZune.VideoInfo {internal static class FinderLayout {
 internal const int ReviewRowHeight=30;internal const int ReviewViewportCap=330;internal const int SearchRowHeight=100;internal const int SearchViewportCap=238;
 internal static int ReviewHeight(int count){return Math.Min(Math.Max(count,1),11)*ReviewRowHeight;}
 internal static int SearchHeight(int count){return Math.Min(Math.Min(Math.Max(count,0),4)*SearchRowHeight,SearchViewportCap);}
}}
