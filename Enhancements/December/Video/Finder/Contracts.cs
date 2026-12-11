using System;
namespace EnhancedZune.VideoInfo {
 public sealed class ShowCandidate {
  public int Id;public string Name,Url,Summary,PremiereDateIso,Network,Country,PosterUrl;
  public string OriginalPosterUrl;
  public string[] Genres;
 }
 public sealed class EpisodeCandidate {
  public int Id,ShowId,Season;public int? Number;public string Title,AirDateIso,Url,Description;
  internal bool IsSpecial;
  internal bool IsNumberlessSpecial { get { return IsSpecial && !Number.HasValue; } }
 }
 public sealed class CancellationState {
  volatile bool cancelled;public bool IsCancellationRequested{get{return cancelled;}}
  public void Cancel(){cancelled=true;}
  public void ThrowIfCancellationRequested(){if(cancelled)throw new OperationCanceledException();}
 }
 public sealed class VideoMatchPlan {
  public int RowIndex;public ShowCandidate Show;public EpisodeCandidate Episode;internal EpisodeCandidate[] Episodes;public bool Selected;
 }
 public sealed class ParsedVideoName {
  public string Query,Reason;public int? Year,Season;public int[] EpisodeNumbers=new int[0];public bool Ambiguous;
 }
 public sealed class MovieCandidate {
  public int Id;public string Title,OriginalTitle,ReleaseDateIso,Description,PosterUrl,Url;public int? Year;public string[] Genres;
  internal bool IsSearchResult;
  internal bool IsJapaneseAnimation;
 }
 public sealed class MovieHint {
  public string Query,Reason;public int? Year;public bool Ambiguous;
 }
 public sealed class MovieMatchPlan {
  public int RowIndex;public MovieCandidate Movie;public bool Selected;
 }
}
