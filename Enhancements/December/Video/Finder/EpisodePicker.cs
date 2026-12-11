using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using Microsoft.Iris;

namespace EnhancedZune.VideoInfo {
 public sealed partial class FinderDialog {
  static readonly IList emptyPickerOptions = ArrayList.ReadOnly(new ArrayList());
  readonly SortedDictionary<int, List<EpisodeCandidate>> reviewSeasons =
      new SortedDictionary<int, List<EpisodeCandidate>>();
  readonly SortedDictionary<int, List<EpisodeCandidate>> alternateReviewSeasons =
      new SortedDictionary<int, List<EpisodeCandidate>>();
  SortedDictionary<int, List<EpisodeCandidate>> PickerReviewSeasons
  {
   get { return pickerRow != null && pickerRow.UsesAlternateEpisodeOrder ? alternateReviewSeasons : reviewSeasons; }
  }
  IList pickerSeasons = emptyPickerOptions, pickerEpisodes = emptyPickerOptions;
  readonly List<EpisodePickerOption> seasonEpisodes = new List<EpisodePickerOption>();
  VideoReviewRow pickerRow;
  int? pickerSeason;
  bool assignSeveral;
  readonly List<EpisodeCandidate> pickedEpisodes = new List<EpisodeCandidate>();
  string lastPickerFilter;
  object pickerQuery;
  PropertyInfo pickerQueryValue;
  Command pickerFilter, pickerChangeSeason, pickerMultiple, pickerConfirm;
  Choice pickerSingle;

  public bool PickerVisible { get { return pickerRow != null; } }
  public string PickerFileName { get { return PickerVisible ? pickerRow.FileName : ""; } }
  public bool PickerHasSeason { get { return pickerSeason.HasValue; } }
  public bool PickerHasEpisodes { get { return pickerEpisodes.Count != 0; } }
  public string PickerSeasonLabel { get { return PickerHasSeason ? SeasonText(pickerSeason.Value) : ""; } }
  public IList PickerSeasons { get { return pickerSeasons; } }
  public IList PickerEpisodes { get { return pickerEpisodes; } }
  public object PickerQuery { get { return pickerQuery; } }
  public Command PickerFilter { get { return pickerFilter; } }
  public Command PickerChangeSeason { get { return pickerChangeSeason; } }
  public Command PickerMultiple { get { return pickerMultiple; } }
  public Command PickerConfirm { get { return pickerConfirm; } }
  public bool PickerAssigningSeveral { get { return assignSeveral; } }
  public bool PickerCanAssignSeveral {
   get { return PickerHasSeason && !assignSeveral && pickerRow != null && (!pickerRow.Matched || !pickerRow.Include.Value); }
  }
  public string PickerHeading { get { return assignSeveral ? "Assign episodes" : "Match episode"; } }
  public string PickerChoiceHint {
   get { return assignSeveral ? "Check all episodes contained in this file." : "Choose the episode contained in this file."; }
  }

  void InitializeEpisodePicker() {
   Type textType = query.GetType();
   pickerQuery = Activator.CreateInstance(textType, true);
   textType.GetProperty("MaxLength").SetValue(pickerQuery, 200, null);
   pickerQueryValue = textType.GetProperty("Value");
   textType.GetEvent("ValueChanged").AddEventHandler(pickerQuery, new EventHandler(PickerQueryChanged));
   pickerFilter = new Command(this, "Search episodes", delegate { FilterEpisodes(); });
   pickerChangeSeason = new Command(this, "CHANGE SEASON", delegate { ChoosePickerSeason(null); });
   pickerMultiple = new Command(this, "ASSIGN MULTIPLE EPISODES", delegate {
    if (!PickerCanAssignSeveral) return;
    assignSeveral = true;
    ChoosePickerSeason(pickerSeason);
   });
   pickerConfirm = new Command(this, "SELECT EPISODE", delegate { ConfirmPickerChoice(); });
   pickerConfirm.Available = false;
  }

  void ReadReviewSeasons(EpisodeCandidate[] episodes, int showId) {
   alternateReviewSeasons.Clear();
   ReadReviewSeasons(episodes, showId, reviewSeasons);
  }

  static void ReadReviewSeasons(EpisodeCandidate[] episodes, int showId, SortedDictionary<int, List<EpisodeCandidate>> seasons) {
   seasons.Clear();
   foreach (EpisodeCandidate episode in episodes) {
    if (episode == null || episode.Id <= 0 || episode.ShowId != showId || episode.Season < 0 ||
        String.IsNullOrEmpty(episode.Title)) continue;
    if (episode.Number.HasValue ? episode.Number.Value <= 0 : !episode.IsNumberlessSpecial) continue;
    List<EpisodeCandidate> season;
    if (!seasons.TryGetValue(episode.Season, out season)) {
     season = new List<EpisodeCandidate>();
     seasons.Add(episode.Season, season);
    }
    season.Add(episode);
   }
   foreach (List<EpisodeCandidate> season in seasons.Values) OrderSeason(season);
  }

  static void OrderSeason(List<EpisodeCandidate> season) {
   List<EpisodeCandidate> specials = season.FindAll(delegate(EpisodeCandidate episode) {
    return !episode.Number.HasValue;
   });
   season.RemoveAll(delegate(EpisodeCandidate episode) { return !episode.Number.HasValue; });
   season.Sort(delegate(EpisodeCandidate first, EpisodeCandidate second) {
    int order = first.Number.Value.CompareTo(second.Number.Value);
    return order != 0 ? order : first.Id.CompareTo(second.Id);
   });
   specials.Sort(delegate(EpisodeCandidate first, EpisodeCandidate second) {
    int order = String.IsNullOrEmpty(first.AirDateIso).CompareTo(String.IsNullOrEmpty(second.AirDateIso));
    if (order == 0) order = StringComparer.Ordinal.Compare(first.AirDateIso, second.AirDateIso);
    return order != 0 ? order : first.Id.CompareTo(second.Id);
   });
   foreach (EpisodeCandidate special in specials) {
    int index = String.IsNullOrEmpty(special.AirDateIso) ? -1 :
        season.FindIndex(delegate(EpisodeCandidate episode) {
         return episode.Number.HasValue && !String.IsNullOrEmpty(episode.AirDateIso) &&
             StringComparer.Ordinal.Compare(episode.AirDateIso, special.AirDateIso) > 0;
        });
    if (index < 0) season.Add(special);
    else season.Insert(index, special);
   }
  }

  internal bool CanPickEpisode { get { return reviewSeasons.Count != 0; } }

  internal void OpenEpisodePicker(VideoReviewRow row, int? detectedSeason) {
   if (closed || busy || !review || movieMode || PickerVisible || !rows.Contains(row) || !CanPickEpisode) return;
   pickerRow = row;
   ArrayList choices = new ArrayList();
   foreach (int season in PickerReviewSeasons.Keys) {
    int capturedSeason = season;
    choices.Add(new EpisodePickerOption(this, SeasonText(season), null,
        delegate { if (Object.ReferenceEquals(pickerRow, row)) ChoosePickerSeason(capturedSeason); }));
   }
   pickerSeasons = ArrayList.ReadOnly(choices);
   if (PickerReviewSeasons.Count == 1)
    foreach (int season in PickerReviewSeasons.Keys) detectedSeason = season;
   ChoosePickerSeason(detectedSeason.HasValue && PickerReviewSeasons.ContainsKey(detectedSeason.Value)
       ? detectedSeason : null);
   FirePropertyChanged("PickerSeasons");
   FirePropertyChanged("PickerFileName");
   PickerVisibilityChanged();
  }

  static string SeasonText(int season) {
   return season == 0 ? "Specials" : "Season " + season.ToString(CultureInfo.CurrentCulture);
  }

  void ChoosePickerSeason(int? season) {
   if (!PickerVisible || closed || busy) return;
   List<EpisodeCandidate> candidates = null;
   if (season.HasValue && !PickerReviewSeasons.TryGetValue(season.Value, out candidates)) return;
   if (pickerSeason != season) pickedEpisodes.Clear();
   pickerSeason = season;
   seasonEpisodes.Clear();
   VideoReviewRow row = pickerRow;
   pickerSingle = new Choice(this);
   int selected = -1;
   if (candidates != null)
    foreach (EpisodeCandidate candidate in candidates) {
     EpisodeCandidate picked = candidate;
     string number = candidate.Number.HasValue
         ? candidate.Number.Value.ToString(CultureInfo.CurrentCulture) : "SP";
     string title = number + ". " + candidate.Title;
     EpisodePickerOption option = new EpisodePickerOption(this, title, candidate, null);
     if (!assignSeveral && row.MatchesEpisode(candidate) && selected < 0) selected = seasonEpisodes.Count;
     option.SingleChoice = pickerSingle;
     option.AllowCheck = candidate.Number.HasValue && !candidate.IsSpecial;
     option.Check = new BooleanChoice(option, title);
     option.Check.Value = pickedEpisodes.Contains(candidate);
     option.Check.ChosenChanged += delegate { TogglePickedEpisode(picked); };
     seasonEpisodes.Add(option);
    }
   Command[] options = new Command[seasonEpisodes.Count];
   for (int index = 0; index < options.Length; index++) options[index] = seasonEpisodes[index].Choose;
   pickerSingle.Options = options;
   if (selected < 0) pickerSingle.Clear();
   else pickerSingle.ChosenIndex = selected;
   pickerSingle.ChosenChanged += delegate { RefreshPickerConfirmation(); };
   lastPickerFilter = null;
   pickerQueryValue.SetValue(pickerQuery, "", null);
   FilterEpisodes();
   pickerFilter.Available = PickerHasSeason;
   pickerChangeSeason.Available = PickerHasSeason && PickerReviewSeasons.Count > 1;
   RefreshPickerConfirmation();
   FirePropertyChanged("PickerHasSeason");
   FirePropertyChanged("PickerSeasonLabel");
   FirePropertyChanged("PickerCanAssignSeveral");
   FirePropertyChanged("PickerAssigningSeveral");
   FirePropertyChanged("PickerHeading");
   FirePropertyChanged("PickerChoiceHint");
  }

  void PickerQueryChanged(object sender, EventArgs args) { FilterEpisodes(); }

  public void FilterEpisodes() {
   if (!PickerVisible || closed || busy) return;
   string text = ((string)pickerQueryValue.GetValue(pickerQuery, null) ?? "").Trim();
   if (text == lastPickerFilter) return;
   lastPickerFilter = text;
   int number;
   bool numeric = Int32.TryParse(text, NumberStyles.None, CultureInfo.CurrentCulture, out number);
   bool specials = String.Equals(text, "SP", StringComparison.OrdinalIgnoreCase) ||
                   String.Equals(text, "SP.", StringComparison.OrdinalIgnoreCase);
   CompareInfo comparer = CultureInfo.CurrentCulture.CompareInfo;
   ArrayList matches = new ArrayList();
   foreach (EpisodePickerOption option in seasonEpisodes) {
    if (text.Length == 0 || (numeric ? option.Episode.Number == number :
        specials ? !option.Episode.Number.HasValue :
        comparer.IndexOf(option.Episode.Title, text, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0))
     matches.Add(option);
   }
   pickerEpisodes = ArrayList.ReadOnly(matches);
   FirePropertyChanged("PickerEpisodes");
   FirePropertyChanged("PickerHasEpisodes");
  }

  void TogglePickedEpisode(EpisodeCandidate episode) {
   if (!PickerVisible || !assignSeveral || closed || busy || !episode.Number.HasValue || episode.IsSpecial) return;
   if (!pickedEpisodes.Remove(episode)) pickedEpisodes.Add(episode);
   RefreshPickerConfirmation();
  }

  void RefreshPickerConfirmation() {
   pickerConfirm.Description = assignSeveral ? "ASSIGN EPISODES" : "SELECT EPISODE";
   pickerConfirm.Available = PickerVisible && PickerHasSeason && (assignSeveral ? pickedEpisodes.Count >= 2 : pickerSingle.ChosenIndex >= 0);
  }

  void ConfirmPickerChoice() {
   if (!PickerVisible || !PickerHasSeason || busy || closed) return;
   if (assignSeveral) {
    if (pickedEpisodes.Count < 2) return;
    pickerRow.SetEpisodes(pickedEpisodes.ToArray());
    pickerRow.Include.Value = true;
    CloseEpisodePicker();
   } else {
    int selected = pickerSingle.ChosenIndex;
    if (selected >= 0 && selected < seasonEpisodes.Count) ChoosePickerEpisode(seasonEpisodes[selected].Episode, pickerRow);
   }
  }

  void ChoosePickerEpisode(EpisodeCandidate episode, VideoReviewRow row) {
   if (row == null || !Object.ReferenceEquals(pickerRow, row) || closed || busy ||
       (episode != null && episode.Season != pickerSeason)) return;
   row.SetEpisode(episode);
   row.Include.Value = true;
   CloseEpisodePicker();
  }

  void CloseEpisodePicker() {
   assignSeveral = false;
   pickedEpisodes.Clear();
   pickerRow = null;
   pickerSeason = null;
   pickerSeasons = pickerEpisodes = emptyPickerOptions;
   seasonEpisodes.Clear();
   pickerFilter.Available = false;
   pickerChangeSeason.Available = false;
   PickerVisibilityChanged();
  }

  void PickerVisibilityChanged() {
   FirePropertyChanged("PickerVisible");
   FirePropertyChanged("DialogWidth");
   FirePropertyChanged("Buttons");
   RefreshCommands();
  }
 }

 public sealed class EpisodePickerOption : ModelItem {
  readonly Command choose;
  Choice singleChoice;
  BooleanChoice check;
  bool allowCheck;
  internal readonly EpisodeCandidate Episode;
  internal EpisodePickerOption(FinderDialog owner, string title, EpisodeCandidate episode, EventHandler selected)
      : base(owner) {
   Episode = episode;
   choose = new Command(this, title, selected);
  }
  public Command Choose { get { return choose; } }
  public Choice SingleChoice { get { return singleChoice; } internal set { singleChoice = value; } }
  public BooleanChoice Check { get { return check; } internal set { check = value; } }
  public bool AllowCheck { get { return allowCheck; } internal set { allowCheck = value; } }
 }
}
