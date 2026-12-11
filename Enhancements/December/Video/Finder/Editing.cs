using System;using System.Collections;using System.Collections.Generic;using System.Globalization;using System.IO;using System.Reflection;using Microsoft.Iris;using ZuneUI;
namespace EnhancedZune.VideoInfo {
 public sealed class VideoEditRow {
  internal object Target;internal MetadataEditVideo Model;internal VideoEditContext Owner;
  int targetIndex;string filePath,displayName,existingSeries,existingSeason,existingEpisode,existingTitle,existingAirDate;
  public int TargetIndex{get{return targetIndex;}internal set{targetIndex=value;}}public string FilePath{get{return filePath;}internal set{filePath=value;}}public string DisplayName{get{return displayName;}internal set{displayName=value;}}
  public string ExistingSeries{get{return existingSeries;}internal set{existingSeries=value;}}public string ExistingSeason{get{return existingSeason;}internal set{existingSeason=value;}}public string ExistingEpisode{get{return existingEpisode;}internal set{existingEpisode=value;}}public string ExistingTitle{get{return existingTitle;}internal set{existingTitle=value;}}public string ExistingAirDate{get{return existingAirDate;}internal set{existingAirDate=value;}}
  // Identification reads current structured draft values, never the display title.
  public string GetCurrentValue(string field){return Editing.IdentityValue(Owner,this,field);}
  public int? GetCurrentNumber(string field){if(field!="SeasonNumber"&&field!="EpisodeNumber")return null;int value;if(!Int32.TryParse(GetCurrentValue(field),NumberStyles.Integer,CultureInfo.InvariantCulture,out value)||value<0)return null;if(field=="EpisodeNumber"&&value==0)return null;return value;}
 }
 public sealed class VideoEditContext {
  internal readonly Dictionary<int, EpisodeCandidate[]> CombinedEpisodes = new Dictionary<int, EpisodeCandidate[]>();
  internal MetadataEditMedia Draft;internal IList Items;internal FinderPropertySource Source;internal readonly Dictionary<int,Dictionary<string,string>> Overlay=new Dictionary<int,Dictionary<string,string>>();internal Dictionary<string,string> StageBaseline=new Dictionary<string,string>();internal Dictionary<string,string> SummaryCommon=new Dictionary<string,string>(),PreviewValues=new Dictionary<string,string>();
  List<VideoEditRow> rows;public List<VideoEditRow> Rows{get{return rows;}internal set{rows=value;}}public bool HasPending{get{return Overlay.Count!=0;}}
 }
 public static class Editing {
  static readonly object gate=new object();static readonly List<WeakReference> contexts=new List<WeakReference>();
  internal static readonly string[] Names={"Title","TitleYomi","ArtistName","Genre","ConductorName","ComposerName","CategoryId","SeriesTitle","SeasonNumber","EpisodeNumber","ReleaseDate","Description"};
  internal static readonly FieldInfo SourceField=typeof(MetadataEditMedia).GetField("_source",BindingFlags.NonPublic|BindingFlags.Instance);
  static readonly FieldInfo MediaListField=typeof(MetadataEditMedia).GetField("_mediaList",BindingFlags.NonPublic|BindingFlags.Instance);
  static readonly FieldInfo Descriptors=typeof(MetadataEditVideo).GetField("s_properties",BindingFlags.NonPublic|BindingFlags.Static);
  static readonly MethodInfo Initialize=typeof(MetadataEditMedia).GetMethod("Initialize",BindingFlags.NonPublic|BindingFlags.Public|BindingFlags.Instance,null,new Type[]{typeof(IList),typeof(PropertyDescriptor[])},null);
  internal static MetadataEditVideo Single(object item,PropertySource source){ArrayList list=new ArrayList();list.Add(item);MetadataEditVideo model=new MetadataEditVideo(list);if(source!=DataProviderObjectPropertySource.Instance){SourceField.SetValue(model,source);Initialize.Invoke(model,new object[]{list,(PropertyDescriptor[])Descriptors.GetValue(null)});}return model;}
  internal static MetadataEditProperty Property(MetadataEditMedia model,string name){return model.GetProperty(name);}
  internal static string Text(MetadataEditMedia model,string name){MetadataEditProperty p=Property(model,name);return p==null?null:p.Value;}
  public static void PrepareDraft(MetadataEditMedia draft){DraftAggregation.Prepare(draft);}
  public static bool IsCommitCompleted(VideoEditContext context){return context!=null&&context.Source.Completed;}
  public static bool HasCommitStarted(VideoEditContext context){return context!=null&&context.Source.CommitStarted;}
  public static object BeginFinishSnapshot(VideoEditContext context){if(context==null)throw new ArgumentNullException("context");FinishSnapshot snapshot=new FinishSnapshot();snapshot.CombinedEpisodes=new Dictionary<int,EpisodeCandidate[]>(context.CombinedEpisodes);foreach(KeyValuePair<int,Dictionary<string,string>> item in context.Overlay)snapshot.Overlay.Add(item.Key,new Dictionary<string,string>(item.Value));snapshot.Baseline=new Dictionary<string,string>(context.StageBaseline);snapshot.Common=new Dictionary<string,string>(context.SummaryCommon);snapshot.Preview=new Dictionary<string,string>(context.PreviewValues);foreach(string name in Names){MetadataEditProperty p=Property(context.Draft,name);if(p!=null){PendingProperty pending=new PendingProperty();pending.Value=p.Value;pending.Modified=p.Modified;pending.Valid=p.Valid;snapshot.Properties[name]=pending;}}return snapshot;}
  public static bool RestoreFailedFinish(VideoEditContext context,object value){FinishSnapshot snapshot=value as FinishSnapshot;if(context==null||snapshot==null||context.Source.CommitStarted)return false;context.CombinedEpisodes.Clear();foreach(KeyValuePair<int,EpisodeCandidate[]> item in snapshot.CombinedEpisodes)context.CombinedEpisodes.Add(item.Key,item.Value);context.Overlay.Clear();foreach(KeyValuePair<int,Dictionary<string,string>> item in snapshot.Overlay)context.Overlay.Add(item.Key,new Dictionary<string,string>(item.Value));context.StageBaseline=new Dictionary<string,string>(snapshot.Baseline);context.SummaryCommon=new Dictionary<string,string>(snapshot.Common);context.PreviewValues=new Dictionary<string,string>(snapshot.Preview);foreach(KeyValuePair<string,PendingProperty> item in snapshot.Properties){MetadataEditProperty p=Property(context.Draft,item.Key);p.Value=item.Value.Value;DraftAggregation.SetFlags(p,item.Value.Modified,item.Value.Valid);}context.Source.ResetPrepared();RefreshRows(context);return true;}
  public static bool IsTvDraft(MetadataEditMedia draft){try{return draft!=null&&Convert.ToInt32(draft.GetPropertyData(MetadataEditMedia.CategoryDescriptor),CultureInfo.InvariantCulture)==5;}catch{return false;}}
  static VideoEditContext Existing(MetadataEditMedia draft){lock(gate){VideoEditContext found=null;for(int i=contexts.Count-1;i>=0;i--){VideoEditContext c=contexts[i].Target as VideoEditContext;if(c==null)contexts.RemoveAt(i);else if(Object.ReferenceEquals(c.Draft,draft))found=c;}return found;}}
  public static bool HasPendingOrModified(MetadataEditMedia draft){if(draft==null)return false;VideoEditContext c=Existing(draft);return draft.IsModified()||(c!=null&&c.HasPending);}
  public static VideoEditContext CreateContext(MetadataEditMedia draft,IList items){if(draft==null)throw new ArgumentException("Select videos first.");IList retained=MediaListField==null?null:MediaListField.GetValue(draft)as IList;FeatureLog.Write("context targets captured="+(items==null?-1:items.Count)+" retained="+(retained==null?-1:retained.Count));if(items==null||items.Count==0)items=retained;if(items==null||items.Count==0)throw new ArgumentException("Select videos first.");PrepareDraft(draft);VideoEditContext old=Existing(draft);if(old!=null){RefreshRows(old);return old;}
   if(SourceField==null||Descriptors==null||Initialize==null)throw new MissingMemberException("Original Video editing mechanism unavailable.");PropertySource original=SourceField.GetValue(draft)as PropertySource;if(original==null)throw new InvalidOperationException("Original metadata source unavailable.");VideoEditContext c=new VideoEditContext();c.Draft=draft;c.Items=new ArrayList(items);c.Rows=new List<VideoEditRow>();c.Source=new FinderPropertySource(c,original);
   for(int i=0;i<c.Items.Count;i++){object item=c.Items[i];DataProviderObject data=item as DataProviderObject;string path=data==null?null:data.GetProperty("FilePath")as string;VideoEditRow row=new VideoEditRow();row.Owner=c;row.Target=item;row.TargetIndex=i;row.FilePath=path??"";row.Model=Single(item,original);row.DisplayName=String.IsNullOrEmpty(path)?Text(row.Model,"Title"):Path.GetFileName(path);c.Rows.Add(row);}
   SourceField.SetValue(draft,c.Source);lock(gate){contexts.Add(new WeakReference(c));}RefreshRows(c);return c;}
  internal static string Effective(VideoEditContext c,VideoEditRow row,string name){MetadataEditProperty parent=Property(c.Draft,name);Dictionary<string,string> values;string proposed,baseline;bool has=c.Overlay.TryGetValue(row.TargetIndex,out values)&&values.TryGetValue(name,out proposed);if(parent!=null&&parent.Modified&&parent.Value!=parent.Descriptor.MultiValueString&&(!has||!c.StageBaseline.TryGetValue(name,out baseline)||parent.Value!=baseline))return parent.Value;if(has)return values[name];string common;if(c.SummaryCommon.TryGetValue(name,out common))return common;if(parent!=null&&parent.Modified&&parent.Value!=parent.Descriptor.MultiValueString)return parent.Value;return Text(row.Model,name);}
  internal static string IdentityValue(VideoEditContext c,VideoEditRow row,string field){if(c==null||row==null||(field!="SeriesTitle"&&field!="SeasonNumber"&&field!="EpisodeNumber"))return null;MetadataEditProperty property=Property(c.Draft,field);string value=null;bool pending=property!=null&&property.Modified&&property.Value!=property.Descriptor.MultiValueString;if(pending)value=property.Value;else{Dictionary<string,string> fields;if(c.Overlay.TryGetValue(row.TargetIndex,out fields)&&fields.ContainsKey(field))value=fields[field];else if(c.SummaryCommon.ContainsKey(field))value=c.SummaryCommon[field];else value=Text(row.Model,field);}MetadataEditProperty native=Property(row.Model,field);if(String.IsNullOrEmpty(value)||value==native.Descriptor.UnknownString||value==native.Descriptor.MultiValueString)return null;value=value.Trim();return value.Length==0?null:value;}
  static void RefreshRows(VideoEditContext c){foreach(VideoEditRow r in c.Rows){r.ExistingSeries=Effective(c,r,"SeriesTitle");r.ExistingSeason=Effective(c,r,"SeasonNumber");r.ExistingEpisode=Effective(c,r,"EpisodeNumber");r.ExistingTitle=Effective(c,r,"Title");r.ExistingAirDate=Effective(c,r,"ReleaseDate");}}
  static bool EpisodeUnset(VideoEditContext c,VideoEditRow r){MetadataEditProperty p=Property(r.Model,"EpisodeNumber");string value=Effective(c,r,"EpisodeNumber");if(String.IsNullOrEmpty(value)||value.Trim().Length==0||value==p.Descriptor.UnknownString)return true;if(value==p.Descriptor.MultiValueString||!p.Descriptor.IsValid(value,p.State))return false;object data=p.Descriptor.ConvertFromString(value,p.State);return data is int&&(int)data==0;}
  static bool Missing(VideoEditContext c,VideoEditRow r,string name){MetadataEditProperty p=Property(r.Model,name);string value=Effective(c,r,name);if(String.IsNullOrEmpty(value)||value.Trim().Length==0||value==p.Descriptor.UnknownString)return true;if(value==p.Descriptor.MultiValueString)return false;try{object data=p.Descriptor.ConvertFromString(value,p.State);return data==null||(data is DateTime&&(DateTime)data==DateTime.MinValue)||(name=="EpisodeNumber"&&data is int&&(int)data==0&&p.Descriptor.IsValid(value,p.State))||(name=="SeasonNumber"&&data is int&&(int)data==0&&p.Descriptor.IsValid(value,p.State)&&EpisodeUnset(c,r));}catch{return false;}}
  static void Proposal(VideoEditContext c,VideoEditRow row,Dictionary<string,string> values,string name,object value,bool replace){if(value==null||(!replace&&!Missing(c,row,name)))return;MetadataEditProperty p=Property(row.Model,name);string text=p.Descriptor.ConvertToString(value,p.State);if(String.IsNullOrEmpty(text)||text==p.Descriptor.UnknownString)return;if(!p.Descriptor.IsValid(text,p.State))throw new ArgumentException("Invalid proposed "+name+".");values[name]=text;}
  static DateTime? AirDate(string iso){if(String.IsNullOrEmpty(iso))return null;DateTime date;if(!DateTime.TryParseExact(iso,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out date))throw new ArgumentException("Invalid episode air date.");return new DateTime(date.Year,date.Month,date.Day,0,0,0,DateTimeKind.Utc);}
  public static DateTime? MovieDate(VideoEditRow row){
   if(row==null||row.Model==null||String.IsNullOrEmpty(row.ExistingAirDate))return null;
   MetadataEditProperty property=Property(row.Model,"ReleaseDate");
   if(property==null||row.ExistingAirDate==property.Descriptor.UnknownString||row.ExistingAirDate==property.Descriptor.MultiValueString)return null;
   try{object value=property.Descriptor.ConvertFromString(row.ExistingAirDate,property.State);if(value is DateTime&&(DateTime)value!=DateTime.MinValue)return (DateTime)value;}catch{}
   return null;
  }
  public static void StageMovies(VideoEditContext context,IList plans){
   if(context==null||plans==null)throw new ArgumentNullException();
   DraftAggregation.CaptureCommon(context);
   Dictionary<int,Dictionary<string,string>> next=new Dictionary<int,Dictionary<string,string>>();
   foreach(object value in plans){
    MovieMatchPlan plan=value as MovieMatchPlan;if(plan==null||!plan.Selected)continue;
    if(plan.RowIndex<0||plan.RowIndex>=context.Rows.Count||plan.Movie==null||plan.Movie.Id<=0||String.IsNullOrEmpty(plan.Movie.Title))throw new ArgumentException("Movie selection no longer matches this video.");
    if(next.ContainsKey(plan.RowIndex))throw new ArgumentException("A video has more than one selected movie.");
    VideoEditRow row=context.Rows[plan.RowIndex];Dictionary<string,string> previous;
    Dictionary<string,string> fields=context.Overlay.TryGetValue(plan.RowIndex,out previous)?new Dictionary<string,string>(previous):new Dictionary<string,string>();
    Proposal(context,row,fields,"CategoryId",8,true);
    Proposal(context,row,fields,"Title",plan.Movie.Title,true);
    DateTime? date=AirDate(plan.Movie.ReleaseDateIso);if(date.HasValue)Proposal(context,row,fields,"ReleaseDate",date.Value,true);
    if(!String.IsNullOrEmpty(plan.Movie.Description))Proposal(context,row,fields,"Description",plan.Movie.Description,true);
    Proposal(context,row,fields,"Genre",VideoGenres.Join(plan.Movie.Genres),true);
    next.Add(plan.RowIndex,fields);
   }
   // As with TV proposals, only the retained native draft is staged here.
   context.CombinedEpisodes.Clear();
   context.Overlay.Clear();foreach(KeyValuePair<int,Dictionary<string,string>> pair in next)context.Overlay.Add(pair.Key,pair.Value);
   context.StageBaseline.Clear();foreach(string name in Names)context.StageBaseline[name]=Text(context.Draft,name);
   context.Source.ResetPrepared();
   if(context.Items.Count==1){Dictionary<string,string> fields;if(context.Overlay.TryGetValue(0,out fields))foreach(KeyValuePair<string,string> field in fields){if(field.Key!="CategoryId"&&field.Key!="SeasonNumber"){MetadataEditProperty property=Property(context.Draft,field.Key);property.Value=field.Value;}}foreach(string name in Names)context.StageBaseline[name]=Text(context.Draft,name);}
   DraftAggregation.Refresh(context);foreach(string name in Names)context.StageBaseline[name]=Text(context.Draft,name);RefreshRows(context);
  }
  public static void StageSelected(VideoEditContext context,IList plans,bool replaceExisting,bool classifyTv){
   if(context==null||plans==null)throw new ArgumentNullException();
   DraftAggregation.CaptureCommon(context);
   Dictionary<int,Dictionary<string,string>> next=new Dictionary<int,Dictionary<string,string>>();
   foreach(object value in plans){
    VideoMatchPlan plan=value as VideoMatchPlan;
    if(plan==null||!plan.Selected)continue;
    EpisodeCandidate episode=plan.Episode;
    if(plan.RowIndex<0||plan.RowIndex>=context.Rows.Count||plan.Show==null||episode==null||episode.ShowId!=plan.Show.Id)
     throw new ArgumentException("Episode selection no longer matches this video.");
    if(next.ContainsKey(plan.RowIndex))throw new ArgumentException("A video has more than one selected episode.");
    VideoEditRow row=context.Rows[plan.RowIndex];
    Dictionary<string,string> previous;
    Dictionary<string,string> fields=context.Overlay.TryGetValue(plan.RowIndex,out previous)?
        new Dictionary<string,string>(previous):new Dictionary<string,string>();
    if(classifyTv)Proposal(context,row,fields,"CategoryId",5,true);
    Proposal(context,row,fields,"SeriesTitle",plan.Show.Name,replaceExisting);
    Proposal(context,row,fields,"SeasonNumber",episode.Season,replaceExisting);
    if(episode.IsNumberlessSpecial&&(replaceExisting||Missing(context,row,"EpisodeNumber")))
     fields["EpisodeNumber"]=EpisodeSpecial.Label;
    else if(episode.Number.HasValue)
     Proposal(context,row,fields,"EpisodeNumber",episode.Number.Value,replaceExisting);
    Proposal(context,row,fields,"Title",plan.Episodes == null ? episode.Title : MultiEpisodeAssignment.Titles(plan.Episodes),replaceExisting);
    string description = plan.Episodes == null ? episode.Description : MultiEpisodeAssignment.Description(plan.Episodes);
    if(!String.IsNullOrEmpty(description))Proposal(context,row,fields,"Description",description,replaceExisting);
    DateTime? date=AirDate(episode.AirDateIso);
    if(date.HasValue)Proposal(context,row,fields,"ReleaseDate",date.Value,replaceExisting);
    Proposal(context,row,fields,"Genre",VideoGenres.Join(plan.Show.Genres),replaceExisting);
    if(fields.Count!=0)next.Add(plan.RowIndex,fields);
   }
   context.CombinedEpisodes.Clear();
   foreach (object value in plans) {
    VideoMatchPlan plan = value as VideoMatchPlan;
    if (plan != null && plan.Selected && plan.Episodes != null && next.ContainsKey(plan.RowIndex))
     context.CombinedEpisodes.Add(plan.RowIndex, plan.Episodes);
   }
   // No native setter is reached here. Only accepted pending row values change.
   context.Overlay.Clear();foreach(KeyValuePair<int,Dictionary<string,string>> pair in next)context.Overlay.Add(pair.Key,pair.Value);context.StageBaseline.Clear();foreach(string name in Names)context.StageBaseline[name]=Text(context.Draft,name);context.Source.ResetPrepared();
   // Mirror ordinary single-item values, leaving SP to the per-file save below.
   if(context.Items.Count==1){Dictionary<string,string> fields;if(context.Overlay.TryGetValue(0,out fields))foreach(KeyValuePair<string,string> field in fields){if(field.Key!="CategoryId"&&field.Key!="SeasonNumber"&&(field.Key!="EpisodeNumber"||!EpisodeSpecial.IsLabel(field.Value))){MetadataEditProperty p=Property(context.Draft,field.Key);p.Value=field.Value;}}foreach(string name in Names)context.StageBaseline[name]=Text(context.Draft,name);}
   DraftAggregation.Refresh(context);foreach(string name in Names)context.StageBaseline[name]=Text(context.Draft,name);RefreshRows(context);
  }
 }
 internal sealed class FinderPropertySource:PropertySource {
  readonly VideoEditContext context;readonly PropertySource original;readonly Dictionary<object,Dictionary<string,object>> common=new Dictionary<object,Dictionary<string,object>>();Dictionary<object,MetadataEditVideo> prepared;readonly Dictionary<object,bool> done=new Dictionary<object,bool>();
  readonly Dictionary<object,KeyValuePair<string,bool>> preparedEpisodeFlags=new Dictionary<object,KeyValuePair<string,bool>>();
  internal FinderPropertySource(VideoEditContext c,PropertySource source){context=c;original=source;}
  bool commitStarted;internal bool CommitStarted{get{return commitStarted;}}internal bool Completed{get{if(prepared==null||!commitStarted)return false;foreach(object item in context.Items)if(!done.ContainsKey(item))return false;return true;}}
  internal string CommittedSeriesTitle(int rowIndex)
  {
   if (!Completed || rowIndex < 0 || rowIndex >= context.Rows.Count) return null;
   MetadataEditVideo saved = prepared[context.Rows[rowIndex].Target];
   return Editing.IsTvDraft(saved) ? Editing.Text(saved, "SeriesTitle") : null;
  }
  internal DataProviderObject CommittedMovie(int rowIndex)
  {
   if (!Completed || rowIndex < 0 || rowIndex >= context.Rows.Count) return null;
   object target = context.Rows[rowIndex].Target;
   MetadataEditVideo saved = prepared[target];
   object category = saved.GetPropertyData(MetadataEditMedia.CategoryDescriptor);
   return category is int && (int)category == 8 ? target as DataProviderObject : null;
  }
  public override bool NeedsCommit{get{return true;}}
  public override object Get(object item,PropertyDescriptor property){return original.Get(item,property);}
  public override void Set(object item,PropertyDescriptor property,object value){Dictionary<string,object> fields;if(!common.TryGetValue(item,out fields)){fields=new Dictionary<string,object>();common[item]=fields;}fields[property.DescriptorName]=value;}
  readonly List<VideoFileEdit> committedFileEdits=new List<VideoFileEdit>();
  internal void QueueCommittedFileEdits(){
   VideoFileWriteQueue.Enqueue(new List<VideoFileEdit>(committedFileEdits));
   committedFileEdits.Clear();
  }
  internal void ResetPrepared(){prepared=null;done.Clear();common.Clear();preparedEpisodeFlags.Clear();committedFileEdits.Clear();commitStarted=false;}
  void Prepare(){
   if(prepared!=null)return;
   preparedEpisodeFlags.Clear();
   Dictionary<object,MetadataEditVideo> all=new Dictionary<object,MetadataEditVideo>();
   foreach(VideoEditRow row in context.Rows){
    MetadataEditVideo model=Editing.Single(row.Target,original);
    bool? markSpecial=null;
    foreach(KeyValuePair<string,string> pending in context.SummaryCommon){
     MetadataEditProperty p=Editing.Property(model,pending.Key);
     p.State=Editing.Property(context.Draft,pending.Key).State;
     p.Value=pending.Value;
    }
    Dictionary<string,object> edits;
    if(common.TryGetValue(row.Target,out edits))foreach(KeyValuePair<string,object> pair in edits){
     MetadataEditProperty p=Editing.Property(model,pair.Key);
     if(p==null)continue;
     p.State=Editing.Property(context.Draft,pair.Key).State;
     string value=p.Descriptor.ConvertToString(pair.Value,p.State);
     p.Value=pair.Key=="Genre"?ManualGenreEdit.ForFinder(context.Draft,p,value):value;
     if(pair.Key=="EpisodeNumber")markSpecial=EpisodeSpecial.IsLabel(Editing.Text(context.Draft,pair.Key));
    }
    Dictionary<string,string> fields;
    if(context.Overlay.TryGetValue(row.TargetIndex,out fields)){
     string category,baseline;
     if(fields.TryGetValue("CategoryId",out category)&&
        (!context.StageBaseline.TryGetValue("CategoryId",out baseline)||Editing.Text(context.Draft,"CategoryId")==baseline))
      Editing.Property(model,"CategoryId").Value=category;
     foreach(KeyValuePair<string,string> pair in fields){
      if(pair.Key=="CategoryId")continue;
      bool changedLater=context.StageBaseline.TryGetValue(pair.Key,out baseline)&&Editing.Text(context.Draft,pair.Key)!=baseline;
      if(changedLater)continue;
      string proposed=pair.Value;
      if(pair.Key=="EpisodeNumber"){
       markSpecial=EpisodeSpecial.IsLabel(proposed);
       if(markSpecial.Value)proposed="0";
      }
      Editing.Property(model,pair.Key).Value=proposed;
     }
    }
    if(!model.IsValid())throw new InvalidOperationException("One or more video fields are invalid. Correct them before saving.");
    if(markSpecial.HasValue){
     string identity=EpisodeSpecial.GetIdentity(row.Target as DataProviderObject);
     if(identity==null&&markSpecial.Value)throw new InvalidOperationException("A local video is required to save SP.");
     if(identity!=null)preparedEpisodeFlags[row.Target]=new KeyValuePair<string,bool>(identity,markSpecial.Value);
    }
    all[row.Target]=model;
   }
   prepared=all;
  }
  public override void Commit(object item){
   try{
    Prepare();
    MetadataEditVideo model;
    if(!prepared.TryGetValue(item,out model))throw new InvalidOperationException("The selected video changed.");
    if(done.ContainsKey(item))return;
    VideoFileEdit fileEdit=null;
    try{
     Dictionary<string,string> approved;
     context.Overlay.TryGetValue(context.Items.IndexOf(item),out approved);
     fileEdit=VideoFileEdit.CaptureFinder(model,item,approved==null?null:approved.Keys);
    }
    catch(Exception error){FeatureLog.Error("prepare Finder file tags",error);}
    commitStarted=true;
    try{model.Commit();}
    catch{if(fileEdit!=null)fileEdit.Complete(false);throw;}
    if(fileEdit!=null)fileEdit.Complete(true);
    if(fileEdit!=null)committedFileEdits.Add(fileEdit);
    KeyValuePair<string,bool> episodeFlag;
    if(preparedEpisodeFlags.TryGetValue(item,out episodeFlag)){
     EpisodeSpecial.Mark(episodeFlag.Key,episodeFlag.Value);
     EpisodeCandidate[] group;
     context.CombinedEpisodes.TryGetValue(context.Items.IndexOf(item), out group);
     MultiEpisodeAssignment.Save(episodeFlag.Key, Editing.Text(model,"SeriesTitle"), Editing.Text(model,"Title"), group);
    }
    done[item]=true;
    FeatureLog.Write("commit_success");
   }catch(Exception error){
    FeatureLog.Write("commit_error "+error.GetType().FullName);
    try{VideoInfoEntry.NativeSaveFailed(context.Draft,error);}catch{}
    throw;
   }
  }
 }
}
