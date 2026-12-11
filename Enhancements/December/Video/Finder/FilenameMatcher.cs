using System;using System.Collections.Generic;using System.Globalization;using System.Text.RegularExpressions;
namespace EnhancedZune.VideoInfo {
 public static class FilenameMatcher {
  const string EpisodeBoundary = @"(?=$|[^\p{L}\d]|Ep?[ ._-]*\d)";
  const string EpisodeAliasPattern = @"Ep[ ._-]*(?<e>[0-9]{1,3})(?!\d)" + EpisodeBoundary;
  const string EpisodeTail =
      @"(?<tail>(?:(?:[ ._-]*E(?:p[ ._-]*)?|[ ._]*-[ ._]*)(?:\d{1,3})(?!\d)" + EpisodeBoundary + @")*)";
  const string EpisodePattern =
      @"S(?<s>\d{1,2})[ ._-]*(?:E(?<e>\d{1,3})(?!\d)|(?<alias>" + EpisodeAliasPattern + @"))" + EpisodeTail;
  static readonly Regex Episode=new Regex(@"(?i)(?<![\p{L}\d])"+EpisodePattern),EmbeddedEpisode=new Regex(@"(?i)"+EpisodePattern);
  static readonly Regex Cross=new Regex(@"(?i)(?<!\d)(?<s>\d{1,2})x(?<e>\d{1,3})(?!\d)(?<tail>(?:[ ._-]*(?:x|E|-)[ ._-]*\d{1,3}(?!\d)(?=$|[^\p{L}\d]|[Ee]\d))*)");
  static readonly Regex SeasonFolder=new Regex(@"(?i)^(?:season[ ._-]*\d+|s\d+|episodes?|tv|tv shows|videos|watch|unwatched)$");
  static readonly Regex ExplicitSeasonFolder = new Regex(@"(?i)^(?:season[ ._-]*|s)(?<s>[0-9]{1,2})$");
  static readonly Regex EpisodeAlias = new Regex(@"(?i)(?<![\p{L}\d])" + EpisodeAliasPattern + EpisodeTail);
  static readonly Regex AliasRange = new Regex(
      @"(?i)^(?:\s*[,/&+\u2013\u2014-]\s*|\s+to\s+)(?:Ep?[ ._-]*)?[0-9]{1,3}" + EpisodeBoundary);
  const string ResolutionPattern = @"1080[pi]|2160p|720p|480p";
  static readonly Regex LeadingResolution = new Regex(@"(?i)^ +(?:" + ResolutionPattern + @")\b");
  static string Clean(string s){s=Regex.Replace(s,@"[._]"," ");s=Regex.Split(s,@"(?i)\b(?:"+ResolutionPattern+@"|bluray|bdrip|webrip|web[- ]?dl|hdtv|x26[45]|hevc|10bit|dual[- ]audio)\b")[0];return Regex.Replace(s,@"\s+"," ").Trim(' ','-','[',']','(',')');}
  public static ParsedVideoName Parse(string path){return ParseCore(path,false,false);}
  static ParsedVideoName ParseCore(string path,bool allowEmbedded,bool hasStoredSeason){ParsedVideoName p=new ParsedVideoName();p.Query="";p.Reason="No explicit season and episode number.";if(String.IsNullOrEmpty(path))return p;
   string[] parts=path.Split(new char[]{'\\','/'},StringSplitOptions.RemoveEmptyEntries);if(parts.Length==0)return p;string stem=parts[parts.Length-1];int dot=stem.LastIndexOf('.');if(dot>=0&&Regex.IsMatch(stem.Substring(dot+1),@"^[A-Za-z0-9]{2,5}$"))stem=stem.Substring(0,dot);
   Regex marker=allowEmbedded?EmbeddedEpisode:Episode;
   Match m=marker.Match(stem);
   Match cross=Cross.Match(stem);
   if(!m.Success)m=cross;
   Match leadingEpisode=EpisodeAlias.Match(stem);
   Match seasonFolder=parts.Length>1?ExplicitSeasonFolder.Match(parts[parts.Length-2].Trim()):
       System.Text.RegularExpressions.Match.Empty;
   bool hasLeadingEpisode=leadingEpisode.Success&&leadingEpisode.Index==0&&(seasonFolder.Success||hasStoredSeason);
   bool useEpisodeOnly=!m.Success&&hasLeadingEpisode;
   if(useEpisodeOnly)m=leadingEpisode;
   string title=m.Success?Clean(stem.Substring(0,m.Index)):Clean(stem);
   if(!m.Success){
    int bareNumber;
    if(NumberOnlyEpisodeMatcher.TryReadNumber(path,out bareNumber)){
     title="";
     if(seasonFolder.Success)p.Season=Int32.Parse(seasonFolder.Groups["s"].Value,CultureInfo.InvariantCulture);
    }
    string seriesName;
    int episodeNumber;
    if(SeasonlessEpisodeMatcher.TryReadName(path,out seriesName,out episodeNumber)){
     title=seriesName;
     if(seasonFolder.Success)p.Season=Int32.Parse(seasonFolder.Groups["s"].Value,CultureInfo.InvariantCulture);
    }
   }
   if(m.Success){
    Group seasonGroup=useEpisodeOnly?seasonFolder.Groups["s"]:m.Groups["s"];
    if(seasonGroup.Success)p.Season=Int32.Parse(seasonGroup.Value,CultureInfo.InvariantCulture);
    List<int> numbers=new List<int>();
    numbers.Add(Int32.Parse(m.Groups["e"].Value,CultureInfo.InvariantCulture));
    foreach(Match n in Regex.Matches(m.Groups["tail"].Value,@"\d+"))
     numbers.Add(Int32.Parse(n.Value,CultureInfo.InvariantCulture));
    p.EpisodeNumbers=numbers.ToArray();
    string remainder=stem.Substring(m.Index+m.Length);
    bool alias=m.Groups["alias"].Success;
    p.Ambiguous=numbers.Count!=1||marker.Matches(stem).Count>1||Cross.Matches(stem).Count>1||
        (Regex.IsMatch(remainder,@"^[ +&]+\d")&&!LeadingResolution.IsMatch(remainder))||
        (hasLeadingEpisode&&!useEpisodeOnly)||
        ((alias||useEpisodeOnly)&&(EpisodeAlias.IsMatch(remainder)||AliasRange.IsMatch(remainder)))||
        (alias&&cross.Success);
    p.Reason=p.Ambiguous?"Combined or ranged episodes need manual review.":null;
   }
   if(String.IsNullOrEmpty(title)){for(int i=parts.Length-2;i>=0;i--){string folder=Clean(parts[i]);if(SeasonFolder.IsMatch(folder)||(useEpisodeOnly&&folder=="أعلى جودة"))continue;folder=Regex.Split(folder,@"(?i)\bSeason\b|(?<![\p{L}\d])S\d{1,2}(?:[ ._-]|$)")[0];folder=Clean(folder);if(folder.Length>0){title=folder;break;}}}
   Match year=Regex.Match(title,@"\b(?<year>(?:19|20)\d{2})\b");if(year.Success&&title.Substring(0,year.Index).Trim(' ','-','[','(').Length>0){p.Year=Int32.Parse(year.Groups["year"].Value,CultureInfo.InvariantCulture);title=title.Substring(0,year.Index).Trim(' ','-','[','(');}
   p.Query=Clean(title);if(p.Query.Length==0)p.Reason="Enter the series name.";return p;
  }
  public static ParsedVideoName ParseWithMetadata(string path,string seriesTitle,int? season,int? episode){
   string series=(seriesTitle??"").Trim();bool credible=false;try{series=TVmazeProvider.SearchQuery(series);credible=series.Length>0&&Regex.IsMatch(series,@"[\p{L}\p{N}]");}catch(ArgumentException){}
   bool numbered=episode.HasValue&&episode.Value>0&&episode.Value<=999999;
   bool hasStoredSeason=season.HasValue&&season.Value>=0&&season.Value<=999999&&(season.Value>0||numbered);
   ParsedVideoName result=ParseCore(path,credible,hasStoredSeason);if(credible)result.Query=series;
   if(hasStoredSeason)result.Season=season.Value;
   // A combined file never becomes a single episode just because one native
   // episode number is present. Keep it unresolved for explicit user review.
   if(!result.Ambiguous&&numbered)result.EpisodeNumbers=new int[]{episode.Value};
   if(!result.Ambiguous)result.Reason=result.Season.HasValue&&result.EpisodeNumbers.Length==1?null:"Season or episode number is unavailable.";
   return result;
  }
  public static EpisodeCandidate Match(ParsedVideoName hint,EpisodeCandidate[] episodes,string currentEpisodeTitle,string path){
   if(hint==null||episodes==null)return null;
   if(hint.Ambiguous)return MatchNumericTitle(hint,episodes,path);
   int count=hint.EpisodeNumbers==null?0:hint.EpisodeNumbers.Length;if(count>1)return null;
   // Explicit complete numbering always wins, including a numbered identity that is not in the provider list.
   if(hint.Season.HasValue&&count==1)return Match(hint,episodes);
   string fileKey=EpisodeTitleKey(EpisodeFileTitle(path)),currentKey=EpisodeTitleKey(EpisodeTitleStem(currentEpisodeTitle));if(currentKey=="UNKNOWN"||currentKey=="UNTITLED"||currentKey=="VIDEO")currentKey="";
   bool fileAmbiguous,currentAmbiguous;EpisodeCandidate file=ExactTitle(hint,episodes,fileKey,out fileAmbiguous),current=ExactTitle(hint,episodes,currentKey,out currentAmbiguous);
   if(fileAmbiguous||currentAmbiguous)return null;if(file!=null&&current!=null&&file.Id!=current.Id)return null;return file??current;
  }
  // The parser also accepts dash-separated ranges. A separated numeric
  // title can override that ambiguity only when the provider confirms it.
  static readonly Regex NumericTitleTail = new Regex(@"^\s+-\s+(?<title>\d.*)$");
  static EpisodeCandidate MatchNumericTitle(ParsedVideoName hint, EpisodeCandidate[] episodes, string path)
  {
   if(!hint.Season.HasValue||hint.EpisodeNumbers==null||hint.EpisodeNumbers.Length!=2)return null;
   string stem=EpisodeFileTitle(path);
   MatchCollection markers=Episode.Matches(stem), crosses=Cross.Matches(stem);
   if(markers.Count+crosses.Count!=1)return null;
   Match marker=markers.Count==1?markers[0]:crosses[0];
   Group tail=marker.Groups["tail"];
   if(tail.Length==0||Int32.Parse(marker.Groups["s"].Value,CultureInfo.InvariantCulture)!=hint.Season.Value)return null;
   Match title=NumericTitleTail.Match(stem.Substring(tail.Index));
   if(!title.Success)return null;
   int first=hint.EpisodeNumbers[0], second=hint.EpisodeNumbers[1];
   EpisodeCandidate match=null;
   foreach(EpisodeCandidate episode in episodes)
   {
    if(episode==null||episode.Season!=hint.Season.Value)continue;
    if(episode.Number==second&&second>first)return null;
    if(episode.Number!=first)continue;
    if(match!=null)return null;
    match=episode;
   }
   string key=EpisodeTitleKey(Clean(title.Groups["title"].Value));
   return match!=null&&key.Length>0&&key==EpisodeTitleKey(match.Title)?match:null;
  }
  internal static string EpisodeFileTitle(string value){if(String.IsNullOrEmpty(value))return "";int slash=Math.Max(value.LastIndexOf('\\'),value.LastIndexOf('/'));if(slash>=0)value=value.Substring(slash+1);return EpisodeTitleStem(value);}
  static string EpisodeTitleStem(string value){if(String.IsNullOrEmpty(value))return "";int dot=value.LastIndexOf('.');if(dot>0&&Regex.IsMatch(value.Substring(dot+1),@"(?i)^(?:mkv|mp4|m4v|avi|mov|wmv|webm|mpg|mpeg|m2ts|mts|ts|vob|flv|ogv|asf|3gp|3g2|divx|m2v|ram|rm|rmvb)$"))value=value.Substring(0,dot);return value;}
  internal static string EpisodeTitleKey(string value){return String.IsNullOrEmpty(value)?"":Regex.Replace(value.Normalize(),@"[^\p{L}\p{Nd}]","").ToUpperInvariant();}
  static EpisodeCandidate ExactTitle(ParsedVideoName hint,EpisodeCandidate[] episodes,string key,out bool ambiguous){ambiguous=false;if(key.Length==0)return null;EpisodeCandidate found=null;foreach(EpisodeCandidate episode in episodes){if(episode==null||episode.Id<=0||(hint.Season.HasValue&&episode.Season!=hint.Season.Value))continue;if(hint.EpisodeNumbers!=null&&hint.EpisodeNumbers.Length==1&&episode.Number!=hint.EpisodeNumbers[0])continue;if(EpisodeTitleKey(episode.Title)!=key)continue;if(found!=null){ambiguous=true;return null;}found=episode;}return found;}
  public static EpisodeCandidate Match(ParsedVideoName hint,EpisodeCandidate[] episodes){if(hint==null||hint.Ambiguous||!hint.Season.HasValue||hint.EpisodeNumbers==null||hint.EpisodeNumbers.Length!=1||episodes==null)return null;EpisodeCandidate found=null;foreach(EpisodeCandidate e in episodes)if(e!=null&&e.Number.HasValue&&e.Season==hint.Season.Value&&e.Number.Value==hint.EpisodeNumbers[0]){if(found!=null)return null;found=e;}return found;}
 }
}
