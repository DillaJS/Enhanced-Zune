using System;using System.Collections.Generic;using System.Globalization;using System.Text;using System.Text.RegularExpressions;
namespace EnhancedZune.VideoInfo {
 public static class MovieFilenameMatcher {
  static readonly Regex Technical=new Regex(@"(?i)(?<![\p{L}\d])(?:2160[pi]|1080[pi]|720[pi]|576[pi]|480[pi]|4k|8k|blu[ -]?ray|b[dr]rip|dvd[ -]?rip|webrip|web[ -]?dl|hdtv|x26[45]|h[ .-]?26[45]|hevc|avc|10[ -]?bit|hdr10\+?|hdr|dv|dolby[ -]?vision|aac|ac3|eac3|ddp|dts|remux)(?![\p{L}\d])");
  static readonly Regex RemasteredSuffix=new Regex(@"(?i)[\s-]+remastered$");
  static readonly Regex Episode=new Regex(@"(?i)(?:S\d{1,2}[ ._-]*E\d{1,3}|(?<!\d)\d{1,2}x\d{1,3}(?!\d))");
  static readonly Regex Clip=new Regex(@"(?i)(?<![\p{L}\d])(?:sample|trailer|extras?|featurette|cd[ ._-]*\d+|disc[ ._-]*\d+|disk[ ._-]*\d+)(?![\p{L}\d])");
  static readonly Regex Container=new Regex(@"(?i)^(?:movies?|films?|videos?|watch|unwatched|downloads?|movieboxpro|tv|tv shows|season[ ._-]*\d+|s\d+)$");
  static readonly Regex TechnicalFolder=new Regex(@"(?i)^(?:bdmv|stream|video[ _-]?ts|dvd|disc[ ._-]*\d+|disk[ ._-]*\d+|cd[ ._-]*\d+)$");
  sealed class Name {internal string Title="";internal int? Year;}
  public static MovieHint Parse(string path,string currentTitle,DateTime? currentDate) {
   MovieHint hint=new MovieHint();hint.Query="";string[] parts=(path??"").Split(new char[]{'\\','/'},StringSplitOptions.RemoveEmptyEntries);string leaf=parts.Length==0?"":parts[parts.Length-1];string stem=Stem(leaf);Name file=ParseFilename(stem);Name folder=Parent(parts);string title=(currentTitle??"").Trim();string titleKey=Key(title);
   bool edited=titleKey.Length>0&&titleKey!=Key(stem)&&titleKey!=Key(leaf)&&titleKey!=Key(Clean(stem))&&!Generic(title);
   string cleanedTitle=edited?Clean(title):"";
   Name selected=edited?ParseName(cleanedTitle,false):file;
   if(edited&&!selected.Year.HasValue){Name yearTitle=ParseName(cleanedTitle,true);if(yearTitle.Year.HasValue&&CorroboratesTitle(yearTitle.Title,stem,parts))selected=yearTitle;}
   if(Generic(selected.Title)&&folder.Title.Length>0)selected=folder;
   if(edited){if(!selected.Year.HasValue&&Key(selected.Title)==Key(file.Title))selected.Year=file.Year;if(!selected.Year.HasValue&&Key(selected.Title)==Key(folder.Title))selected.Year=folder.Year;}
   else if(!selected.Year.HasValue&&Key(selected.Title)==Key(folder.Title))selected.Year=folder.Year;
   hint.Query=Generic(selected.Title)?"":selected.Title;hint.Year=currentDate.HasValue&&currentDate.Value!=DateTime.MinValue?(int?)currentDate.Value.Year:selected.Year;
   if(!edited&&Episode.IsMatch(stem)){hint.Ambiguous=true;hint.Reason="An episode-marked filename needs manual movie selection.";}
   else if(Clip.IsMatch(stem)||HasTechnicalFolder(parts)){hint.Ambiguous=true;hint.Reason="A clip or multipart source needs manual movie selection.";}
   else if(hint.Query.Length==0){hint.Reason="Enter the movie title.";}
   return hint;
  }
  public static MovieCandidate Match(MovieHint hint,MovieCandidate[] candidates) {
   return Match(hint,candidates,null);
  }
  internal delegate int? ResolveMovieYear(MovieCandidate candidate);
  internal static MovieCandidate Match(MovieHint hint,MovieCandidate[] candidates,ResolveMovieYear resolveYear) {
   if(hint==null||hint.Ambiguous||String.IsNullOrEmpty(hint.Query)||candidates==null)return null;string wanted=Key(hint.Query);MovieCandidate found=null;Dictionary<int,bool> ids=new Dictionary<int,bool>();
   foreach(MovieCandidate candidate in candidates){
    if(candidate==null||candidate.Id<=0||(Key(candidate.Title)!=wanted&&Key(candidate.OriginalTitle)!=wanted))continue;
    int? year=candidate.Year;
    if(!year.HasValue&&!String.IsNullOrEmpty(candidate.ReleaseDateIso)){int parsed;if(candidate.ReleaseDateIso.Length>=4&&Int32.TryParse(candidate.ReleaseDateIso.Substring(0,4),NumberStyles.None,CultureInfo.InvariantCulture,out parsed))year=parsed;}
    if(hint.Year.HasValue&&year!=hint.Year){
     if(resolveYear==null||resolveYear(candidate)!=hint.Year)continue;
    }
    if(ids.ContainsKey(candidate.Id))continue;
    ids.Add(candidate.Id,true);
    if(found!=null)return null;
    found=candidate;
   }
   return found;
  }
  static Name Parent(string[] parts){for(int index=parts.Length-2;index>=0&&index>=parts.Length-4;index--){string folder=parts[index];if(TechnicalFolder.IsMatch(folder))continue;if(Container.IsMatch(folder))break;Name name=ParseFilename(folder);if(!Generic(name.Title))return name;break;}return new Name();}
  static bool CorroboratesTitle(string title,string stem,string[] parts){string wanted=Key(title);if(wanted.Length==0)return false;if(wanted==Key(Clean(stem)))return true;for(int index=parts.Length-2;index>=0&&index>=parts.Length-4;index--){string folder=parts[index];if(TechnicalFolder.IsMatch(folder))continue;if(Container.IsMatch(folder))break;return wanted==Key(Clean(folder));}return false;}
  static bool HasTechnicalFolder(string[] parts){return parts.Length>1&&TechnicalFolder.IsMatch(parts[parts.Length-2]);}
  static Name ParseFilename(string value) {
   string text=Clean(value);
   Match suffix=RemasteredSuffix.Match(text);
   if(suffix.Success) {
    Name release=ParseName(text.Substring(0,suffix.Index),true);
    if(release.Year.HasValue&&!Generic(release.Title))return release;
   }
   return ParseName(text,true);
  }
  static Name ParseName(string text,bool allowBareYear){Name name=new Name();Match year=Regex.Match(text,@"[\[(](?<year>(?:18|19|20)\d{2})[\])]\s*$");if(year.Success&&year.Index>0&&ValidYear(year.Groups["year"].Value)){name.Year=Int32.Parse(year.Groups["year"].Value,CultureInfo.InvariantCulture);text=text.Substring(0,year.Index);}else if(allowBareYear){year=Regex.Match(text,@"(?<!\d)(?<year>(?:18|19|20)\d{2})\s*$");if(year.Success&&year.Index>0&&ValidYear(year.Groups["year"].Value)){name.Year=Int32.Parse(year.Groups["year"].Value,CultureInfo.InvariantCulture);text=text.Substring(0,year.Index);}}
   name.Title=Regex.Replace(text,@"\s+"," ").Trim(' ','-','[',']','(',')');if(!Episode.IsMatch(name.Title))name.Title=Regex.Replace(name.Title,@"(?<=\p{L})(?=\d{1,4}$)"," ");return name;}
  static bool ValidYear(string text){int year;return Int32.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out year)&&year>=1888&&year<=DateTime.UtcNow.Year+3;}
  static string Stem(string value){int dot=value.LastIndexOf('.');if(dot>0&&Regex.IsMatch(value.Substring(dot+1),@"(?i)^(?:mkv|mp4|m4v|avi|mov|wmv|webm|mpg|mpeg|m2ts|mts|ts|vob|flv|ogv)$"))return value.Substring(0,dot);return value;}
  static string Clean(string value){string text=(value??"").Replace('.',' ').Replace('_',' ');Match noise=Technical.Match(text);if(noise.Success)text=text.Substring(0,noise.Index);Match clip=Clip.Match(text);if(clip.Success)text=text.Substring(0,clip.Index);return Regex.Replace(text,@"\s+"," ").Trim(' ','-','[',']');}
  static bool Generic(string value){string text=(value??"").Trim();return text.Length==0||Regex.IsMatch(text,@"(?i)^(?:movie|video|film|sample|trailer|stream|unknown|untitled|0\d{1,4})$")&&!(text.Length==4&&Regex.IsMatch(text,@"^\d{4}$"));}
  static string Key(string value){if(String.IsNullOrEmpty(value))return "";StringBuilder result=new StringBuilder();foreach(char c in value.Normalize(NormalizationForm.FormD)){UnicodeCategory kind=CharUnicodeInfo.GetUnicodeCategory(c);if(kind!=UnicodeCategory.NonSpacingMark&&Char.IsLetterOrDigit(c))result.Append(Char.ToLowerInvariant(c));}return result.ToString();}
 }
}
