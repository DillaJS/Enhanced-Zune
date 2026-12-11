using System;using System.Collections;using System.Collections.Generic;using System.ComponentModel;using System.Diagnostics;using System.Reflection;using System.Threading;using Microsoft.Iris;using UIXControls;using ZuneUI;
namespace EnhancedZune.VideoInfo {
 public static partial class VideoInfoEntry {
  static readonly object gate=new object();static readonly Dictionary<MetadataEditMedia,WeakReference> pending=new Dictionary<MetadataEditMedia,WeakReference>();
  public static Command CreateFindCommand(MetadataEditMedia draft,IList items,Command validatedOK){Editing.PrepareDraft(draft);return new FindEntry(draft,items,validatedOK).Command;}
  internal static void BeginFinish(MetadataEditMedia draft,FinderDialog dialog){lock(gate){pending[draft]=new WeakReference(dialog);}}
  internal static void EndFinish(MetadataEditMedia draft,FinderDialog dialog){lock(gate){WeakReference value;if(pending.TryGetValue(draft,out value)&&Object.ReferenceEquals(value.Target,dialog))pending.Remove(draft);}}
  static FinderDialog Pending(MetadataEditMedia draft){lock(gate){WeakReference value;return draft!=null&&pending.TryGetValue(draft,out value)?value.Target as FinderDialog:null;}}
  public static string CategoryPlaceholder(MetadataEditProperty property){return property!=null&&property.Value==DraftAggregation.MixedCategories?DraftAggregation.MixedCategories:"";}
  public static bool ValidateForFinish(MetadataEditMedia draft){
   try{
    FinderDialog dialog=Pending(draft);
    if(draft.IsValid()){
     if(dialog!=null)return true;
     if(!EpisodeNumberEdit.Capture(draft))return false;
     if(!ManualGenreEdit.Prepare(draft)){EpisodeNumberEdit.Discard(draft);return false;}
     VideoFileWriteQueue.PrepareManual(draft);
     return true;
    }
    VideoFileWriteQueue.ManualFailed(draft);
    EpisodeNumberEdit.Discard(draft);
    if(dialog!=null)dialog.NativeFailed(null);
    return false;
   }catch(Exception error){NativeSaveFailed(draft,error);throw;}
  }
  public static void NativeSaveCompleted(MetadataEditMedia draft){
   ManualGenreEdit.Release(draft,true);
   FinderDialog dialog=Pending(draft);
   if(dialog!=null)dialog.NativeSaved();
   else{EpisodeNumberEdit.Saved(draft);VideoFileWriteQueue.ManualCompleted(draft);}
  }
  public static void NativeSaveFailed(MetadataEditMedia draft,Exception error){ManualGenreEdit.Release(draft,false);VideoFileWriteQueue.ManualFailed(draft);EpisodeNumberEdit.Discard(draft);if(error!=null)FeatureLog.Error("native finish",error);FinderDialog dialog=Pending(draft);if(dialog!=null)dialog.NativeFailed(error);}
  sealed class FindEntry {
   readonly MetadataEditMedia draft;readonly IList items;readonly Command validatedOK;internal readonly Command Command;
   internal FindEntry(MetadataEditMedia d,IList i,Command ok){draft=d;items=i;validatedOK=ok;Command=new Command(d as IModelItemOwner,"FIND INFO",Clicked);Command.Available=draft!=null;}
   void Clicked(object sender,EventArgs args){FeatureLog.Write("entry clicked ui="+Application.IsApplicationThread);if(!Application.IsApplicationThread||draft==null)return;try{FeatureLog.Write("entry items="+(items==null?"null":items.Count+" type="+items.GetType().FullName));VideoEditContext context=Editing.CreateContext(draft,items);FeatureLog.Write("context rows="+context.Rows.Count);FinderDialog dialog=new FinderDialog(context,validatedOK);dialog.Show();FeatureLog.Write("dialog requested");}catch(Exception error){FeatureLog.Error("entry",error);}}
  }
 }
 public sealed partial class FinderDialog:DialogHelper {
  readonly VideoEditContext context;readonly Command validatedOK;
  ListReleaseBehaviorManager collectionRetention;
  bool finishPending,completionQueued;object finishSnapshot;
  readonly object query=Activator.CreateInstance(typeof(ModelItem).Assembly.GetType("Microsoft.Iris.ModelItems.EditableTextData",true),true);
  readonly Command search,back,apply,source,movies,series;
  IList results=new ArrayList(),rows=new ArrayList();string status="Enter a series title.",summaryTitle,summaryDetails,summaryDescription;Image summaryPoster;
  bool review,busy,movieMode;volatile bool closed;CancellationState cancellation,previewCancellation;int generation,previewGeneration;VideoShowRow previewRow;
  public FinderDialog(VideoEditContext value,Command originalOK):base("res://ZuneShellResources!VideoFindInfo.uix#FinderContentUI"){
   context=value;validatedOK=originalOK;query.GetType().GetProperty("MaxLength").SetValue(query,200,null);
   search=new Command(this,"SEARCH",SearchClicked);back=new Command(this,"BACK",BackClicked);apply=new Command(this,"FINISH",ApplyClicked);
   source=new Command(this,"TVmaze",SourceClicked);movies=new Command(this,"Movies",MoviesClicked);series=new Command(this,"Series",SeriesClicked);
   InitializeEpisodePicker();
   InitializeContinuousNumbering();
   Cancel.Invoked+=CancelClicked;SeedQuery();RefreshCommands();
  }
  internal FinderDialog(VideoEditContext value, Command originalOK, ListReleaseBehaviorManager retention)
   : this(value, originalOK) {
   collectionRetention = retention;
  }
  static ParsedVideoName Hint(VideoEditRow row){return FilenameMatcher.ParseWithMetadata(row.FilePath,row.GetCurrentValue("SeriesTitle"),row.GetCurrentNumber("SeasonNumber"),row.GetCurrentNumber("EpisodeNumber"));}
  static MovieHint MovieIdentity(VideoEditRow row){return MovieFilenameMatcher.Parse(row.FilePath,row.ExistingTitle,Editing.MovieDate(row));}
  bool MovieBatch{get{return movieMode&&context.Rows.Count>1;}}
  const string MovieBatchPrompt="Select Search to match the selected movies.";
  void SeedQuery(){string value="";if(movieMode){if(context.Rows.Count==1)value=MovieIdentity(context.Rows[0]).Query;}else foreach(VideoEditRow row in context.Rows){value=Hint(row).Query;if(!String.IsNullOrEmpty(value))break;}query.GetType().GetProperty("Value").SetValue(query,value??"",null);}
  public int DialogWidth{get{return PickerVisible?550:review?1120:0;}}
  public int SearchViewportHeight{get{return FinderLayout.SearchHeight(results.Count);}}
  public int ReviewViewportHeight{get{return FinderLayout.ReviewHeight(rows.Count);}}
  public bool HasResults{get{return results.Count>0;}}
  public bool MovieMode{get{return movieMode;}}
  public bool ShowReviewSummary{get{return !movieMode||context.Rows.Count==1;}}
  public string SummaryTitle{get{if(MovieBatch)return "Multiple movies";if(!String.IsNullOrEmpty(summaryTitle))return summaryTitle;if(context.Rows.Count==0)return "";VideoEditRow row=context.Rows[0];if(movieMode){MovieHint movie=MovieIdentity(row);return String.IsNullOrEmpty(movie.Query)?CleanHeaderName(row.DisplayName):movie.Query;}string value=row.GetCurrentValue("SeriesTitle");if(!String.IsNullOrEmpty(value))return value;ParsedVideoName hint=Hint(row);return String.IsNullOrEmpty(hint.Query)?CleanHeaderName(row.DisplayName):hint.Query;}}
  internal static string CleanHeaderName(string value){if(String.IsNullOrEmpty(value))return "";int dot=value.LastIndexOf('.');if(dot<=0)return value;string extension=value.Substring(dot).ToLowerInvariant();foreach(string known in new string[]{".mp4",".mkv",".m4v",".avi",".mov",".wmv",".webm",".mpg",".mpeg",".m2ts",".mts",".ts",".vob",".flv",".ogv"})if(extension==known)return value.Substring(0,dot);return value;}
  public string SummaryDetails{get{return summaryDetails??"";}}
  public string SummaryDescription{get{return summaryDescription??"";}}
  public string ReviewGenres{
   get{
    if(movieMode||!review)return String.Empty;
    foreach(VideoReviewRow row in rows)if(row.Matched)return row.ProposedGenres;
    return String.Empty;
   }
  }
  public string SummaryCount{get{return context.Rows.Count==1?"1 video":context.Rows.Count+" videos";}}
  public Image SummaryPoster{get{return summaryPoster;}}
  public bool HasSummaryPoster{get{return summaryPoster!=null;}}
  public string Title{get{return "Find video info";}}public object Query{get{return query;}}
  public IList Results{get{return results;}}public IList Rows{get{return rows;}}public string Status{get{return status;}}
  public bool SearchVisible{get{return !review;}}public bool ReviewVisible{get{return review;}}
  public Command Search{get{return search;}}public Command Back{get{return back;}}public Command Apply{get{return apply;}}public Command Source{get{return source;}}
  public Command Movies{get{return movies;}}public Command Series{get{return series;}}
  public IList Buttons{get{return PickerVisible?new Command[]{back,PickerConfirm}:review?new Command[]{back,apply,Cancel}:new Command[]{search,Cancel};}}
  void State(string message,bool work){status=message;busy=work;FirePropertyChanged("Status");FeatureLog.Write("state notification complete busy="+work);RefreshCommands();}
  void RefreshCommands(){FirePropertyChanged("CanChangeContinuousNumbering");Cancel.Available=!finishPending;search.Available=!closed&&!busy;back.Available=!closed&&!busy;movies.Available=!closed&&!busy;series.Available=!closed&&!busy;movies.Selected=movieMode;series.Selected=!movieMode;bool selected=false;foreach(VideoReviewRow row in rows)if(row.Include.Value&&row.Matched){selected=true;break;}apply.Available=!closed&&!busy&&selected&&!PickerVisible;}
  void NewPhase(bool value){review=value;FirePropertyChanged("SearchVisible");FirePropertyChanged("ReviewVisible");FirePropertyChanged("ReviewGenres");FirePropertyChanged("Buttons");RefreshCommands();}
  void CancelPreview(){previewGeneration++;previewRow=null;if(previewCancellation!=null)previewCancellation.Cancel();previewCancellation=null;}
  CancellationState Begin(){CancelPreview();if(cancellation!=null)cancellation.Cancel();cancellation=new CancellationState();generation++;return cancellation;}
  bool Current(CancellationState token,int version){return !closed&&!token.IsCancellationRequested&&version==generation;}
  void Post(CancellationState token,int version,DeferredInvokeHandler callback){try{if(!Current(token,version))return;Application.DeferredInvoke(delegate(object value){if(!Current(token,version))return;try{callback(value);}catch(Exception error){FeatureLog.Error("finder UI callback",error);State("The search could not be completed. Try again.",false);}},null);}catch(Exception error){FeatureLog.Error("finder dispatch",error);}}
  void MoviesClicked(object sender,EventArgs args){SetMode(true);}
  void SeriesClicked(object sender,EventArgs args){SetMode(false);}
  void SetMode(bool value){if(closed||busy||movieMode==value)return;Begin();movieMode=value;results=new ArrayList();rows=new ArrayList();summaryTitle=summaryDetails=summaryDescription=null;summaryPoster=null;source.Description=value?"TMDB":"TVmaze";SeedQuery();FirePropertyChanged("MovieMode");FirePropertyChanged("Results");FirePropertyChanged("Rows");FirePropertyChanged("SearchViewportHeight");FirePropertyChanged("HasResults");SummaryChanged();NewPhase(false);State(MovieBatch?MovieBatchPrompt:value?"Enter a movie title.":"Enter a series title.",false);}
  void SummaryChanged(){FirePropertyChanged("SummaryTitle");FirePropertyChanged("SummaryDetails");FirePropertyChanged("SummaryDescription");FirePropertyChanged("SummaryPoster");FirePropertyChanged("HasSummaryPoster");}
  void SetSummary(string title,string details,string description){summaryTitle=title;summaryDetails=details;summaryDescription=description;summaryPoster=null;SummaryChanged();}
  void SearchClicked(object sender,EventArgs args){
   if(closed||busy)return;
   string text=((query.GetType().GetProperty("Value").GetValue(query,null)as string)??"").Trim();
   if(MovieBatch){
    LoadMovieReview(null,text);
    return;
   }
   if(text.Length==0)return;
   CancellationState token=Begin();int version=generation;bool isMovie=movieMode;summaryTitle=summaryDetails=summaryDescription=null;summaryPoster=null;SummaryChanged();FeatureLog.Write("search begin mode="+(isMovie?"movie":"series"));State("Searching...",true);
   ThreadPool.QueueUserWorkItem(delegate(object ignored){ShowCandidate[] shows=null;MovieCandidate[] films=null;Exception failure=null;
    try{if(isMovie)films=TMDBWebProvider.Search(text,token);else shows=TVmazeProvider.Search(text,token);}catch(Exception error){failure=error;}
    Post(token,version,delegate(object unused){ArrayList models=new ArrayList();if(isMovie){if(films!=null)foreach(MovieCandidate movie in films)models.Add(new VideoShowRow(this,movie));}else if(shows!=null)foreach(ShowCandidate show in shows)models.Add(new VideoShowRow(this,show));
     results=models;FeatureLog.Write("search complete results="+models.Count+" error="+(failure==null?"none":failure.GetType().Name));FirePropertyChanged("Results");FeatureLog.Write("results notification complete");FirePropertyChanged("SearchViewportHeight");FirePropertyChanged("HasResults");
     State(failure==null?(models.Count==0?(isMovie?"No matching movies found.":"No matching series found."):(isMovie?"Choose a movie.":"Choose a series.")):"The search could not be completed. Try again.",false);LoadResultPosters(models,token,version);if(isMovie)LoadResultMovieDates(token,version);FeatureLog.Write("search UI callback complete");});
   });
  }
  void LoadResultMovieDates(CancellationState token,int version){
   List<VideoShowRow> pending=new List<VideoShowRow>();
   foreach(VideoShowRow row in results)if(row.MovieCandidate.IsSearchResult)pending.Add(row);
   if(pending.Count==0)return;
   ThreadPool.QueueUserWorkItem(delegate(object ignored){
    foreach(VideoShowRow row in pending){
     if(!Current(token,version))return;
     VideoShowRow captured=row;
     MovieCandidate detail;
     try{detail=TMDBWebProvider.GetMovie(captured.MovieCandidate,token);}
     catch(Exception error){
      if(token.IsCancellationRequested)return;
      FeatureLog.Write("search movie date skipped "+error.GetType().Name);
      if(error is FormatException)continue;
      return;
     }
     Post(token,version,delegate(object unused){
      captured.SetMovieDetails(detail);
      if(Object.ReferenceEquals(previewRow,captured)){
       summaryDetails=MovieDate(detail);
       FirePropertyChanged("SummaryDetails");
      }
     });
    }
   });
  }
  void LoadResultPosters(IList models,CancellationState token,int version){ThreadPool.QueueUserWorkItem(delegate(object ignored){foreach(VideoShowRow row in models){if(!Current(token,version))return;string path=null;try{path=PosterCache.Get(row.PosterUrl,token);}catch(Exception error){if(token.IsCancellationRequested)return;FeatureLog.Write("poster skipped "+error.GetType().Name);}if(String.IsNullOrEmpty(path))continue;VideoShowRow captured=row;string local=path;Post(token,version,delegate(object unused){captured.SetPoster(local);});}});}
  void LoadSummaryPoster(string url,CancellationState token,int version){if(String.IsNullOrEmpty(url)||(movieMode&&context.Rows.Count>1))return;int previewVersion=previewGeneration;ThreadPool.QueueUserWorkItem(delegate(object ignored){string path=null;try{path=PosterCache.Get(url,token);}catch(Exception error){if(token.IsCancellationRequested)return;FeatureLog.Write("summary poster skipped "+error.GetType().Name);}if(String.IsNullOrEmpty(path))return;Post(token,version,delegate(object unused){if(previewVersion!=previewGeneration)return;try{summaryPoster=FinderPosterQuality.Create(path,100,150);SummaryChanged();}catch(Exception error){FeatureLog.Write("summary image skipped "+error.GetType().Name);}});});}
  public void Preview(VideoShowRow row){
   if(closed||busy||review||row==null||Object.ReferenceEquals(previewRow,row))return;
   CancelPreview();previewRow=row;previewCancellation=new CancellationState();CancellationState token=previewCancellation;int version=previewGeneration,searchVersion=generation;
   MovieCandidate movie=row.MovieCandidate;ShowCandidate show=row.ShowCandidate;
   if(movie!=null)SetSummary(movie.Title,MovieDate(movie),movie.Description);else if(show!=null)SetSummary(show.Name,show.PremiereDateIso,show.Summary);else return;
   FeatureLog.Write("preview selected mode="+(movie!=null?"movie":"series"));
   ThreadPool.QueueUserWorkItem(delegate(object ignored){MovieCandidate detail=movie;try{if(movie!=null)detail=TMDBWebProvider.GetMovie(movie,token);}catch(Exception error){if(token.IsCancellationRequested)return;FeatureLog.Write("preview detail skipped "+error.GetType().Name);}
    string poster=null;try{poster=PosterCache.Get(detail!=null?detail.PosterUrl:show.PosterUrl,token);}catch(Exception error){if(token.IsCancellationRequested)return;FeatureLog.Write("preview poster skipped "+error.GetType().Name);}
    try{if(!PreviewCurrent(token,version,searchVersion,row))return;Application.DeferredInvoke(delegate(object unused){if(!PreviewCurrent(token,version,searchVersion,row))return;try{if(detail!=null){row.SetMovieDetails(detail);MovieCandidate displayed=row.MovieCandidate;SetSummary(displayed.Title,MovieDate(displayed),displayed.Description);}if(!String.IsNullOrEmpty(poster))summaryPoster=FinderPosterQuality.Create(poster,100,150);SummaryChanged();FeatureLog.Write("preview ready");}catch(Exception error){FeatureLog.Error("preview UI",error);}},null);}catch(Exception error){FeatureLog.Write("preview dispatch skipped "+error.GetType().Name);}
   });
  }
  bool PreviewCurrent(CancellationState token,int version,int searchVersion,VideoShowRow row){return !closed&&!review&&!token.IsCancellationRequested&&version==previewGeneration&&searchVersion==generation&&Object.ReferenceEquals(previewRow,row);}
  internal void Choose(ShowCandidate show){
   if(closed||busy)return;
   ResetContinuousNumbering();
   VideoEditRow[] targets=context.Rows.ToArray();
   ParsedVideoName[] hints=new ParsedVideoName[targets.Length];
   bool moneyHeist = show.Id == MoneyHeistOrder.ShowId;
   string[] paths = new string[targets.Length];
   ParsedVideoName[] fileHints = moneyHeist ? new ParsedVideoName[targets.Length] : null;
   bool netflixBatch = false;
   int[] numbersWithinSeason=new int[targets.Length];
   bool[] markedSpecials=new bool[targets.Length];
   for(int i=0;i<targets.Length;i++){
    VideoEditRow row=targets[i];
    string path = row.FilePath;
    if (moneyHeist)
    {
     DataProviderObject video = row.Target as DataProviderObject;
     object id = video == null ? null : video.GetProperty("LibraryId");
     if (id is int)
      path = VideoInfoEntry.ResolveLocalSeriesEpisodePath((int)id, path) ?? path;
     fileHints[i] = FilenameMatcher.Parse(path);
     netflixBatch |= MoneyHeistOrder.IsNetflix(path, fileHints[i]);
    }
    paths[i] = path;
    int? season=row.GetCurrentNumber("SeasonNumber");
    hints[i]=FilenameMatcher.ParseWithMetadata(path,row.GetCurrentValue("SeriesTitle"),
        season,row.GetCurrentNumber("EpisodeNumber"));
    int number;
    if(hints[i].Season>0&&!hints[i].Ambiguous&&hints[i].EpisodeNumbers.Length==0){
     if(season>0&&hints[i].Season==season&&NumberOnlyEpisodeMatcher.TryReadNumber(path,out number))
      numbersWithinSeason[i]=number;
     markedSpecials[i]=EpisodeSpecial.IsLabel(row.GetCurrentValue("EpisodeNumber"))||
         EpisodeSpecial.IsSpecial(row.Target as DataProviderObject);
    }
   }
   CancellationState token=Begin();int version=generation;
   SetSummary(show.Name,show.PremiereDateIso,show.Summary);
   LoadSummaryPoster(show.PosterUrl,token,version);
   FeatureLog.Write("episodes begin");State("Loading episodes...",true);
   ThreadPool.QueueUserWorkItem(delegate(object ignored){
    EpisodeCandidate[] episodes=null, netflix=null, matches=new EpisodeCandidate[targets.Length];
    ContinuousEpisodeMatcher continuous=null;
    EpisodeCandidate[][] combined=null;
    bool[] useNetflix = moneyHeist ? new bool[targets.Length] : null;
    Exception failure=null;
    try{
     episodes=TVmazeProvider.GetEpisodes(show.Id,token);
     continuous=ContinuousEpisodeMatcher.Create(show,episodes,token);
     if (moneyHeist && netflixBatch)
     {
      try { netflix = TVmazeProvider.GetMoneyHeistNetflix(episodes, token); }
      catch (System.IO.IOException error) { FeatureLog.Write("Netflix order unavailable: " + error.GetType().Name); }
      catch (FormatException error) { FeatureLog.Write("Netflix order unavailable: " + error.GetType().Name); }
      catch (System.Text.DecoderFallbackException error) { FeatureLog.Write("Netflix order unavailable: " + error.GetType().Name); }
     }
     SeasonlessEpisodeMatcher seasonless=new SeasonlessEpisodeMatcher(show,episodes,token);
     NumberOnlyEpisodeMatcher numberOnly=new NumberOnlyEpisodeMatcher(show,episodes);
     for(int i=0;i<targets.Length;i++){
      token.ThrowIfCancellationRequested();
      VideoEditRow row=targets[i];
      if (moneyHeist)
      {
       ParsedVideoName file = fileHints[i];
       useNetflix[i] = netflix != null && MoneyHeistOrder.UseNetflix(paths[i], file, hints[i], netflixBatch);
       if (useNetflix[i])
       {
        // A qualified filename's Part and episode supersede possibly wrong saved broadcast numbers.
        if (MoneyHeistOrder.HasNumber(file)) hints[i] = file;
        matches[i] = FilenameMatcher.Match(hints[i], netflix, row.ExistingTitle, paths[i]);
        continue;
       }
       if (MoneyHeistOrder.IsEarly(file, hints[i]))
       {
        if (!MoneyHeistOrder.IsBroadcast(paths[i], file)) continue;
        if (MoneyHeistOrder.HasNumber(file)) hints[i] = file;
       }
      }
      if(continuous!=null&&!markedSpecials[i]){
       EpisodeCandidate numbered=continuous.MatchExplicitYear(paths[i],hints[i]);
       if(numbered==null)numbered=continuous.Match(hints[i],paths[i]);
       if(numbered!=null){matches[i]=continuous.Original(numbered);continue;}
      }
      if(numbersWithinSeason[i]>0){
       if(!markedSpecials[i])
        matches[i]=numberOnly.MatchWithinSeason(hints[i].Season.Value,numbersWithinSeason[i]);
       continue;
      }
      matches[i]=FilenameMatcher.Match(hints[i],episodes,row.ExistingTitle,paths[i])
          ?? (markedSpecials[i]?null:seasonless.Match(hints[i],paths[i],numberOnly))
          ?? numberOnly.Match(hints[i],paths[i],token);
     }
     if (!moneyHeist || !netflixBatch) combined = MultiEpisodeMatcher.MatchBatch(show, episodes, paths, matches, null);
    }catch(Exception error){failure=error;}
    Post(token,version,delegate(object unused){
     if(failure!=null){
      FeatureLog.Write("episodes error="+failure.GetType().Name);
      State("Episode information could not be loaded. Try again.",false);
      return;
     }
     ReadReviewSeasons(episodes,show.Id);
     OfferContinuousNumbering(continuous,episodes,show.Id);
     if (netflix != null) ReadReviewSeasons(netflix,show.Id,alternateReviewSeasons);
     ArrayList models=new ArrayList();
     for(int i=0;i<targets.Length;i++)
     {
      VideoReviewRow model = new VideoReviewRow(this,targets[i],show,matches[i],hints[i].Season);
      model.UsesAlternateEpisodeOrder = useNetflix != null && useNetflix[i];
      if (combined != null && combined[i] != null) model.SetEpisodes(combined[i]);
      models.Add(model);
     }
     ShowReview(models);
    });
   });
  }
  internal void Choose(MovieCandidate chosen){
   if(closed||busy||context.Rows.Count==0)return;
   LoadMovieReview(chosen,null);
  }

  void LoadMovieReview(MovieCandidate chosen,string batchQuery){
   VideoEditRow[] targets=context.Rows.ToArray();
   MovieHint[] hints=new MovieHint[targets.Length];
   for(int index=0;index<targets.Length;index++)hints[index]=MovieIdentity(targets[index]);
   if(!String.IsNullOrEmpty(batchQuery)&&!String.Equals(batchQuery,hints[0].Query,StringComparison.OrdinalIgnoreCase))
    hints[0]=MovieFilenameMatcher.Parse(null,batchQuery,null);

   CancellationState token=Begin();
   int version=generation;
   if(chosen!=null){
    SetSummary(chosen.Title,MovieDate(chosen),chosen.Description);
    LoadSummaryPoster(chosen.PosterUrl,token,version);
   }
   State(chosen==null?"Searching...":"Loading movie information...",true);
   FeatureLog.Write("movie details begin rows="+targets.Length+" automatic="+(chosen==null));
   ThreadPool.QueueUserWorkItem(delegate(object ignored){
    MovieCandidate[] matches=new MovieCandidate[targets.Length];
    Exception chosenFailure=null;
    for(int index=0;index<targets.Length;index++){
     if(!Current(token,version))return;
     try{
      MovieCandidate match=index==0?chosen:null;
      MovieHint hint=hints[index];
      if(match==null&&!hint.Ambiguous&&!String.IsNullOrEmpty(hint.Query)){
       MovieCandidate[] candidates=TMDBWebProvider.Search(hint.Query,token);
       match=MovieFilenameMatcher.Match(hint,candidates,delegate(MovieCandidate candidate){return TMDBWebProvider.GetMovie(candidate,token).Year;});
      }
      if(match!=null)matches[index]=TMDBWebProvider.GetMovie(match,token);
     }catch(Exception error){
      if(chosen!=null&&index==0)chosenFailure=error;
      else FeatureLog.Write("batch movie unmatched "+error.GetType().Name);
     }
    }
    Post(token,version,delegate(object unused){
     if(chosen!=null){
      MovieCandidate first=matches[0];
      if(chosenFailure!=null||first==null){
       FeatureLog.Write("movie details error="+(chosenFailure==null?"empty":chosenFailure.GetType().Name));
       State("Movie information could not be loaded. Try again.",false);
       return;
      }
      SetSummary(first.Title,MovieDate(first),first.Description);
      LoadSummaryPoster(first.PosterUrl,token,version);
     }
     ArrayList models=new ArrayList();
     for(int index=0;index<targets.Length;index++)models.Add(new VideoReviewRow(this,targets[index],matches[index]));
     ShowReview(models);
    });
   });
  }

  internal static string MovieDate(MovieCandidate movie){
   if(movie.IsSearchResult)return "";
   if(!String.IsNullOrEmpty(movie.ReleaseDateIso))return movie.ReleaseDateIso;
   return movie.Year.HasValue?movie.Year.Value.ToString():"";
  }
  void ShowReview(IList models){rows=movieMode?models:OrderSeriesReview(models);int matched=0;foreach(VideoReviewRow row in rows)if(row.Matched)matched++;FeatureLog.Write("review rows="+models.Count+" matched="+matched);FirePropertyChanged("Rows");NewPhase(true);State("Review the matches. Uncheck any file you do not want to change.",false);}
  internal void SelectionChanged(){FirePropertyChanged("ReviewGenres");RefreshCommands();}
  void BackClicked(object sender,EventArgs args){if(busy)return;if(PickerVisible){CloseEpisodePicker();return;}bool resumeDates=movieMode&&review;NewPhase(false);State(MovieBatch?MovieBatchPrompt:movieMode?"Choose a movie or search again.":"Choose a series or search again.",false);if(resumeDates)LoadResultMovieDates(cancellation,generation);}
  void ApplyClicked(object sender,EventArgs args){if(closed||busy||PickerVisible)return;try{ArrayList plans=new ArrayList();foreach(VideoReviewRow row in rows)if(row.Include.Value&&row.Matched)plans.Add(movieMode?(object)row.MoviePlan:row.Plan);if(plans.Count==0)return;if(validatedOK==null)throw new InvalidOperationException("Original save action unavailable.");finishSnapshot=Editing.BeginFinishSnapshot(context);if(movieMode){Editing.StageMovies(context,plans);pendingMoviePlans=plans;}else {Editing.StageSelected(context,plans,true,true);pendingSeriesPlans=plans;}finishPending=true;completionQueued=false;VideoInfoEntry.BeginFinish(context.Draft,this);State(status,true);FeatureLog.Write("finish requested rows="+plans.Count);validatedOK.Invoke();}catch(Exception error){FeatureLog.Error("finish",error);RestoreFinish();State("The information could not be applied. Your current edits were kept.",false);}}
  internal void NativeSaved(){if(closed||!finishPending||completionQueued)return;completionQueued=true;try{Application.DeferredInvoke(delegate(object unused){if(closed||!finishPending)return;if(Editing.IsCommitCompleted(context)){FeatureLog.Write("finish native commit complete");context.Source.QueueCommittedFileEdits();RememberCommittedSeriesCover();RememberCommittedMoviePosters();Close();}else{RestoreFinish();State("The information could not be applied. Your current edits were kept.",false);}},null);}catch(Exception error){FeatureLog.Error("finish completion dispatch",error);RestoreFinish();}}
  internal void NativeFailed(Exception error){if(closed||!finishPending||completionQueued)return;completionQueued=true;try{Application.DeferredInvoke(delegate(object unused){if(closed||!finishPending)return;RestoreFinish();State("The information could not be applied. Your current edits were kept.",false);},null);}catch(Exception failure){FeatureLog.Error("finish failure dispatch",failure);RestoreFinish();}}
  void RestoreFinish(){pendingSeriesPlans=null;pendingMoviePlans=null;if(finishSnapshot!=null)Editing.RestoreFailedFinish(context,finishSnapshot);finishSnapshot=null;finishPending=false;completionQueued=false;VideoInfoEntry.EndFinish(context.Draft,this);RefreshCommands();}
  void CancelClicked(object sender,EventArgs args){if(finishPending)return;if(PickerVisible){CloseEpisodePicker();return;}FeatureLog.Write("finder cancelled");Close();}
  void Close(){
   if(closed)return;
   closed=true;
   pendingSeriesPlans=null;
   pendingMoviePlans=null;
   try{
    CancelPreview();
    VideoInfoEntry.EndFinish(context.Draft,this);
    generation++;
    if(cancellation!=null)cancellation.Cancel();
    Hide();
   }finally{
    if(collectionRetention!=null){
     collectionRetention.RestoreDefaultBehavior();
     collectionRetention=null;
    }
   }
  }
  void SourceClicked(object sender,EventArgs args){try{Process.Start(movieMode?"https://www.themoviedb.org/":"https://www.tvmaze.com/");}catch{}}
 }
 public sealed class VideoShowRow:ModelItem {
  readonly FinderDialog dialog;readonly ShowCandidate show;readonly MovieCandidate movie;readonly Command choose,preview;Image poster;
  MovieCandidate movieDetails;
  internal VideoShowRow(FinderDialog d,ShowCandidate value):base(d){dialog=d;show=value;choose=new Command(this,value.Name,delegate(object sender,EventArgs e){dialog.Choose(show);});preview=new Command(this,value.Name,delegate(object sender,EventArgs e){dialog.Preview(this);});}
  internal VideoShowRow(FinderDialog d,MovieCandidate value):base(d){dialog=d;movie=value;choose=new Command(this,value.Title,delegate(object sender,EventArgs e){dialog.Choose(MovieCandidate);});preview=new Command(this,value.Title,delegate(object sender,EventArgs e){dialog.Preview(this);});}
  internal MovieCandidate MovieCandidate{get{return movieDetails??movie;}}internal ShowCandidate ShowCandidate{get{return show;}}
  public Command Choose{get{return choose;}}public Command PreviewCommand{get{return preview;}}
  public string Details{get{return movie!=null?FinderDialog.MovieDate(MovieCandidate):(show.PremiereDateIso??"")+"  "+(show.Network??"")+"  "+(show.Country??"");}}
  internal void SetMovieDetails(MovieCandidate detail){
   if(movie==null||detail.Id!=movie.Id||detail.IsSearchResult||Object.ReferenceEquals(movieDetails,detail))return;
   movieDetails=detail;
   FirePropertyChanged("Details");
  }
  internal string PosterUrl{get{return movie!=null?movie.PosterUrl:show.PosterUrl;}}
  public Image Poster{get{return poster;}}
  public bool HasPoster{get{return poster!=null;}}
  internal void SetPoster(string local){try{poster=FinderPosterQuality.Create(local,64,90);FirePropertyChanged("Poster");FirePropertyChanged("HasPoster");}catch(Exception error){FeatureLog.Write("result image skipped "+error.GetType().Name);}}
 }
 public sealed class VideoReviewRow:ModelItem {
  readonly FinderDialog dialog;readonly VideoEditRow original;readonly ShowCandidate show;readonly MovieCandidate movie;readonly BooleanChoice include;readonly Command pickEpisode,pickEpisodeAction;
  EpisodeCandidate episode;
  internal EpisodeCandidate[] ReviewEpisodes;
  internal VideoReviewRow(FinderDialog d,VideoEditRow row,ShowCandidate s,EpisodeCandidate e,int? detectedSeason):base(d){
   dialog=d;original=row;show=s;episode=e;include=Choice(e!=null);
   pickEpisode=new Command(this,PickerLabel,delegate {
    dialog.OpenEpisodePicker(this,episode==null?detectedSeason:(int?)episode.Season);
   });
   pickEpisode.Available=dialog.CanPickEpisode;
   pickEpisodeAction=new Command(this,"CHOOSE EPISODES",delegate {
    dialog.OpenEpisodePicker(this,episode==null?detectedSeason:(int?)episode.Season);
   });
   pickEpisodeAction.Available=dialog.CanPickEpisode;
  }
  internal VideoReviewRow(FinderDialog d,VideoEditRow row,MovieCandidate value):base(d){dialog=d;original=row;movie=value;include=Choice(value!=null);}
  BooleanChoice Choice(bool matched){BooleanChoice value=new BooleanChoice(this,"");value.Value=matched;value.ChosenChanged+=delegate(object sender,EventArgs args){FirePropertyChanged("ShowEpisodeAction");dialog.SelectionChanged();};return value;}
  public BooleanChoice Include{get{return include;}}public bool Matched{get{return movie!=null||episode!=null;}}
  public Command PickEpisode{get{return pickEpisode;}}
  public Command PickEpisodeAction{get{return pickEpisodeAction;}}
  public bool ShowEpisodeAction{get{return pickEpisodeAction!=null&&pickEpisodeAction.Available&&(episode==null||!include.Value);}}
  string PickerLabel{get{return episode==null?"Select episode":EpisodeTitle;}}
  internal bool UsesAlternateEpisodeOrder;
  internal bool MatchesEpisode(EpisodeCandidate candidate){
   return ReviewEpisodes == null ? episode != null && episode.Id == candidate.Id :
    Array.Exists(ReviewEpisodes, delegate(EpisodeCandidate item) { return item.Id == candidate.Id; });
  }
  internal void SetEpisodes(EpisodeCandidate[] choices) {
   EpisodeCandidate[] ordered = MultiEpisodeAssignment.Ordered(choices);
   if (ordered == null) return;
   ReviewEpisodes = ordered;
   UpdateEpisode(ordered[0]);
  }
  internal void SetEpisode(EpisodeCandidate selected){
   if(ReviewEpisodes==null&&Object.ReferenceEquals(episode,selected))return;
   ReviewEpisodes=null;
   UpdateEpisode(selected);
  }
  void UpdateEpisode(EpisodeCandidate selected){
   bool includeMatch=selected!=null&&(episode==null||include.Value);
   episode=selected;
   pickEpisode.Description=PickerLabel;
   FirePropertyChanged("Matched");
   FirePropertyChanged("ShowEpisodeAction");
   FirePropertyChanged("Series");
   FirePropertyChanged("Season");
   FirePropertyChanged("Episode");
   FirePropertyChanged("EpisodeTitle");
   FirePropertyChanged("AirDate");
   FirePropertyChanged("ProposedGenres");
   include.Value=includeMatch;
   dialog.SelectionChanged();
  }
  public string FileName{get{return original.DisplayName;}}public string Series{get{return episode==null?"Not matched":show.Name;}}
  public string Season{get{return episode==null?"":episode.Season.ToString();}}
  public string Episode{get{return ReviewEpisodes!=null?MultiEpisodeAssignment.Numbers(ReviewEpisodes):episode==null?"":episode.IsNumberlessSpecial?EpisodeSpecial.Label:episode.Number.HasValue?episode.Number.Value.ToString():"";}}
  public string EpisodeTitle{get{return ReviewEpisodes!=null?MultiEpisodeAssignment.Titles(ReviewEpisodes):episode==null?"":episode.Title;}}public string AirDate{get{return episode==null?"":episode.AirDateIso;}}
  public string MovieTitle{get{return movie==null?"Not matched":movie.Title;}}public string ReleaseDate{get{return movie==null?"":movie.ReleaseDateIso??"";}}
  public string Description{get{return movie==null?"":movie.Description??"";}}
  public string ProposedGenres{
   get{
    if(movie!=null)return VideoGenres.Join(movie.Genres);
    return episode==null||show==null?String.Empty:VideoGenres.Join(show.Genres);
   }
  }
  internal EpisodeCandidate ReviewEpisode{get{return episode;}}
  internal int OriginalIndex{get{return original.TargetIndex;}}
  internal VideoMatchPlan Plan{get{VideoMatchPlan p=new VideoMatchPlan();p.RowIndex=original.TargetIndex;p.Show=show;p.Episode=episode;p.Episodes=ReviewEpisodes;p.Selected=include.Value;return p;}}
  internal MovieMatchPlan MoviePlan{get{MovieMatchPlan p=new MovieMatchPlan();p.RowIndex=original.TargetIndex;p.Movie=movie;p.Selected=include.Value;return p;}}
 }
}
