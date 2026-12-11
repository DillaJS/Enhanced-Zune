using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace EnhancedZune.VideoInfo {
 internal sealed class SeasonlessEpisodeMatcher {
  const string Quality = @"(?:480p|576p|720p|1080[pi]|1440p|2160p|4320p|4k|bluray|bdrip|webrip|web[- ]?dl|hdtv|x26[45]|h[.]?26[45]|hevc|av1|10bit)";
  const string ReleaseQualityToken = @"(?:" + Quality + @"|hi10p)";
  static readonly Regex KnownReleaseTag = new Regex(@"\A(?:" + ReleaseQualityToken +
      @"(?:[ ._-]+" + ReleaseQualityToken + @")*|[a-f0-9]{8})\z",
      RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
  static readonly Regex ReleaseLabel = new Regex(@"\A(?=.*\p{L})[\p{L}\p{M}\p{Nd} ._+\-&'’]+\z",
      RegexOptions.CultureInvariant);
  static readonly Regex EpisodeTag = new Regex(
      @"\A(?:(?:episodes?|ep?|seasons?|parts?)[ ._-]*[0-9]|s[0-9]+[ ._-]*e[0-9]|" +
      @"[0-9]+x[0-9]|(?:specials?|ova|oad|ona)(?:\b|[0-9]))",
      RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
  static readonly Regex EpisodeName = new Regex(
    @"\A(?<show>.+?)\s+[-\u2013\u2014]\s+(?<number>[0-9]{1,4})" +
    @"(?:(?:\s+[-\u2013\u2014])?\s*(?:\[(?<tag>[^\[\]\r\n]+)\]\s*)+)?\s*\z",
    RegexOptions.CultureInvariant);
  static readonly Regex NumberedPrefix = new Regex(@"\s+[-\u2013\u2014]\s+[0-9]+\z");

  static readonly Regex LeadingReleaseGroups = new Regex(@"\A(?:\[[^\[\]\r\n]+\]\s+)+");

  readonly int showId;
  readonly string canonicalName;
  readonly CancellationState cancel;
  readonly Dictionary<int, EpisodeCandidate> numberedEpisodes;
  string[] aliases;

  internal SeasonlessEpisodeMatcher(ShowCandidate show, EpisodeCandidate[] episodes, CancellationState cancel) {
   showId=show.Id;
   canonicalName=FilenameMatcher.EpisodeTitleKey(show.Name);
   this.cancel=cancel;
   numberedEpisodes=ReadSingleSeason(showId, episodes);
  }

  static Dictionary<int, EpisodeCandidate> ReadSingleSeason(int showId, EpisodeCandidate[] episodes) {
   Dictionary<int, EpisodeCandidate> numbered=new Dictionary<int, EpisodeCandidate>();
   int season=0;
   foreach(EpisodeCandidate episode in episodes) {
    if(episode==null||episode.Id<=0||episode.ShowId!=showId||episode.IsSpecial||episode.Season<=0)continue;
    if(season!=0&&episode.Season!=season)return null;
    season=episode.Season;
    if(!episode.Number.HasValue||episode.Number.Value<=0)continue;
    int number=episode.Number.Value;
    // Repeated provider numbers in the same season are unresolved.
    numbered[number]=numbered.ContainsKey(number)?null:episode;
   }
   return numbered;
  }

  internal EpisodeCandidate Match(ParsedVideoName hint, string path, NumberOnlyEpisodeMatcher numbers) {
   if(hint==null||hint.Ambiguous||hint.EpisodeNumbers==null||hint.EpisodeNumbers.Length!=0||
      (!hint.Season.HasValue&&numberedEpisodes==null))return null;
   string seriesName;
   int number;
   if(!TryReadName(path,out seriesName,out number))return null;
   EpisodeCandidate episode;
   if(hint.Season.HasValue)
    episode=numbers.MatchWithinSeason(hint.Season.Value,number);
   else if(!numberedEpisodes.TryGetValue(number,out episode))return null;
   if(episode==null)return null;

   return IsMatchingShowName(seriesName)?episode:null;
  }

  internal bool IsMatchingShowName(string seriesName) {
   if(String.IsNullOrEmpty(seriesName))return false;
   string nameKey=FilenameMatcher.EpisodeTitleKey(seriesName);
   string withoutGroup=FilenameMatcher.EpisodeTitleKey(LeadingReleaseGroups.Replace(seriesName,""));
   if(nameKey.Length==0)return false;
   if(nameKey==canonicalName||withoutGroup==canonicalName)return true;
   string[] names=ReadAliases();
   return Array.IndexOf(names,nameKey)>=0||Array.IndexOf(names,withoutGroup)>=0;
  }

  internal static bool TryReadName(string path,out string seriesName,out int number) {
   Match name=EpisodeName.Match(FilenameMatcher.EpisodeFileTitle(path));
   seriesName="";
   number=0;
   if(!name.Success)return false;
   foreach(Capture captured in name.Groups["tag"].Captures) {
    string tag=captured.Value.Trim();
    // Names of release groups and encoders may vary. A second episode
    // indicator or an unexplained numeric tag needs manual review.
    if(!KnownReleaseTag.IsMatch(tag)&&(!ReleaseLabel.IsMatch(tag)||EpisodeTag.IsMatch(tag)))return false;
   }
   string show=name.Groups["show"].Value.Trim();
   int episode=Int32.Parse(name.Groups["number"].Value,CultureInfo.InvariantCulture);
   if(show.Length==0||episode<=0||NumberedPrefix.IsMatch(show))return false;
   seriesName=show;
   number=episode;
   return true;
  }

  string[] ReadAliases() {
   if(aliases!=null)return aliases;
   // The chosen series may have an alternate title. A failed alias lookup
   // leaves those rows available for review and keeps ordinary matches usable.
   try {
    aliases=TVmazeProvider.GetAliases(showId,cancel);
    for(int i=0;i<aliases.Length;i++)aliases[i]=FilenameMatcher.EpisodeTitleKey(aliases[i]);
   } catch(IOException error) {
    SkipAliases(error);
   } catch(FormatException error) {
    SkipAliases(error);
   } catch(DecoderFallbackException error) {
    SkipAliases(error);
   }
   return aliases;
  }

  void SkipAliases(Exception error) {
   aliases=new string[0];
   FeatureLog.Write("episode aliases skipped "+error.GetType().Name);
  }
 }
}
