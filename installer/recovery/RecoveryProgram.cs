using System;
using System.IO;
using System.Linq;
using System.Drawing;
using System.Windows.Forms;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Collections.Generic;
using System.Globalization;
using System.Web.Script.Serialization;
using EnhancedZune.NextSetup;
using EnhancedZune.CombinedSetup;

namespace EnhancedZune.Recovery {
 static class RecoveryProgram {
  internal static Stream Resource(string name) {
   Stream stream=Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
   if(stream==null)throw new IOException("The recovery tool is missing a required file.");
   return stream;
  }
  internal static ReleaseManifest Manifest() {
   using(StreamReader reader=new StreamReader(Resource("release-manifest.json"))) {
    ReleaseManifest manifest=new JavaScriptSerializer{MaxJsonLength=8*1024*1024}.Deserialize<ReleaseManifest>(reader.ReadToEnd());
    CombinedEngine.ValidateManifest(manifest);return manifest;
   }
  }
  internal static string Backup(Context context,string name) {
   if(String.IsNullOrEmpty(name)||name!=Path.GetFileName(name)||name.IndexOfAny(new[]{'/',(char)92,':','\0'})>=0)
    throw new IOException("The selected backup could not be identified.");
   return Path.Combine(context.BackupRoot,name);
  }
  [STAThread]static int Main(string[] args) {
   try {
    Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
    ReleaseManifest manifest=Manifest();
    if(args.Length==1&&args[0]=="--inspect") {
     Context current=SetupIdentity.Current();
     Console.WriteLine(new JavaScriptSerializer().Serialize(new{Backups=CombinedEngine.ListRecovery(current,manifest),ProgramFilesOnly=true,CollectionAndPreferencesRestored=false}));return 0;
    }
    if(args.Length==2&&args[0]=="--render") {
     Directory.CreateDirectory(args[1]);
     using(RecoveryWindow window=new RecoveryWindow(SetupIdentity.Current(),manifest,null,true))window.Render(args[1]);return 0;
    }
    bool elevated=args.Length==5&&args[0]=="--elevated";
    if(args.Length!=0&&!elevated)throw new ArgumentException("Invalid recovery request.");
    Context context=elevated?SetupIdentity.ElevatedContext(args.Take(4).ToArray()):SetupIdentity.Current();
    string selected=elevated?Backup(context,args[4]):null;
    using(RecoveryWindow window=new RecoveryWindow(context,manifest,selected,false)) {
     Application.Run(window);return window.ExitCode;
    }
   } catch(Exception error) {
    if(args.Length>0&&args[0]!="--elevated")Console.Error.WriteLine(error);
    else MessageBox.Show(error.Message,"Enhanced Zune recovery",MessageBoxButtons.OK,MessageBoxIcon.Error);
    return 1;
   }
  }
 }
 sealed class BackupChoice {
  internal RecoveryInfo Info;
  public override string ToString(){return Info.CreatedUtc.ToLocalTime().ToString("d MMMM yyyy, HH:mm:ss",CultureInfo.CurrentCulture)+"  —  "+Info.Version;}
 }
 sealed class RecoveryWindow:Form {
  readonly Context context;readonly ReleaseManifest manifest;readonly string automatic;
  readonly Label title=new Label(),body=new Label();readonly ListBox backups=new ListBox();
  readonly Button restore=new Button(),close=new Button(),details=new Button();
  readonly List<Image> images=new List<Image>();readonly List<string> log=new List<string>();
  bool busy;internal int ExitCode=1;
  Image Asset(string name){using(Stream stream=RecoveryProgram.Resource(name))using(Image image=Image.FromStream(stream)){Image result=(Image)image.Clone();images.Add(result);return result;}}
  internal RecoveryWindow(Context current,ReleaseManifest release,string selected,bool preview) {
   context=current;manifest=release;automatic=selected;
   Text="Enhanced Zune recovery";FormBorderStyle=FormBorderStyle.None;StartPosition=FormStartPosition.CenterScreen;
   AutoScaleDimensions=new SizeF(96,96);AutoScaleMode=AutoScaleMode.Dpi;ClientSize=new Size(820,500);MinimumSize=Size;
   DoubleBuffered=true;BackgroundImage=Asset("background.png");BackgroundImageLayout=ImageLayout.Stretch;BackColor=Color.FromArgb(14,13,26);
   Controls.Add(new PictureBox{Image=Asset("wordmark.png"),Location=new Point(36,24),Size=new Size(144,56),SizeMode=PictureBoxSizeMode.StretchImage,BackColor=Color.Transparent});
   Controls.Add(new Label{Text="enhanced",Font=new Font("Segoe UI",23,GraphicsUnit.Pixel),ForeColor=Color.FromArgb(183,179,186),BackColor=Color.Transparent,Location=new Point(187,42),Size=new Size(350,34)});
   title.Font=new Font("Segoe UI",29,GraphicsUnit.Pixel);title.ForeColor=Color.White;title.BackColor=Color.Transparent;title.SetBounds(36,115,750,45);title.Text="RESTORE ZUNE";Controls.Add(title);
   body.Font=new Font("Segoe UI",20,GraphicsUnit.Pixel);body.ForeColor=Color.FromArgb(208,205,213);body.BackColor=Color.Transparent;body.SetBounds(36,174,750,83);
   body.Text="Restore Zune's program files from a setup backup.\nYour current Collection and preferences stay in place.";Controls.Add(body);
   backups.SetBounds(38,270,744,117);backups.Font=new Font("Segoe UI",19,GraphicsUnit.Pixel);backups.BorderStyle=BorderStyle.FixedSingle;
   backups.BackColor=Color.FromArgb(245,243,246);backups.ForeColor=Color.FromArgb(40,40,40);backups.IntegralHeight=false;
   backups.SelectedIndexChanged+=delegate{restore.Enabled=!busy&&backups.SelectedItem!=null;};Controls.Add(backups);
   Image button=Asset("button.png"),disabled=Asset("button-disabled.png");
   foreach(Button target in new[]{close,restore}) {
    target.FlatStyle=FlatStyle.Flat;target.FlatAppearance.BorderSize=0;target.Font=new Font("Segoe UI",18,FontStyle.Bold,GraphicsUnit.Pixel);
    target.ForeColor=Color.FromArgb(40,40,40);target.BackColor=Color.Transparent;target.BackgroundImage=button;target.BackgroundImageLayout=ImageLayout.Stretch;
    target.SetBounds(target==close?490:650,426,132,48);
    target.EnabledChanged+=delegate(object sender,EventArgs e){Button control=(Button)sender;control.BackgroundImage=control.Enabled?button:disabled;};Controls.Add(target);
   }
   close.Text="CLOSE";close.Click+=delegate{if(!busy)Close();};restore.Text="RESTORE";restore.Enabled=false;restore.Click+=delegate{Start();};
   details.Text="Show details";details.FlatStyle=FlatStyle.Flat;details.FlatAppearance.BorderSize=0;details.Font=new Font("Segoe UI",17,GraphicsUnit.Pixel);
   details.ForeColor=Color.FromArgb(240,0,163);details.BackColor=Color.Transparent;details.SetBounds(28,426,170,45);details.Visible=false;
   details.Click+=delegate{using(Form dialog=new Form{Text="Recovery details",Size=new Size(800,520),StartPosition=FormStartPosition.CenterParent}){dialog.Controls.Add(new TextBox{Dock=DockStyle.Fill,Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Both,WordWrap=false,Font=new Font("Consolas",10),Text=String.Join(Environment.NewLine,log.ToArray())});dialog.ShowDialog(this);}};Controls.Add(details);
   FormClosing+=delegate(object sender,FormClosingEventArgs e){if(busy)e.Cancel=true;};
   if(preview) {
    backups.Items.Add(new BackupChoice{Info=new RecoveryInfo{Path="preview",CreatedUtc=new DateTime(2026,11,16,10,30,0,DateTimeKind.Utc),Version="Enhanced Zune",Status="Installed"}});
    backups.SelectedIndex=0;
   } else try {
    foreach(RecoveryInfo info in CombinedEngine.ListRecovery(context,manifest))backups.Items.Add(new BackupChoice{Info=info});
    if(backups.Items.Count>0)backups.SelectedIndex=0;
    else body.Text="No matching setup backups were found for this installation.\nYour files have been left unchanged.";
   } catch(Exception error){Failure(error);}
   Shown+=delegate{if(automatic!=null)BeginInvoke(new Action(Start));};
  }
  protected override void WndProc(ref Message message){base.WndProc(ref message);if(message.Msg==0x84&&message.Result==(IntPtr)1&&PointToClient(Cursor.Position).Y<100)message.Result=(IntPtr)2;}
  void Stage(string text){if(InvokeRequired){BeginInvoke(new Action<string>(Stage),text);return;}body.Text=text+"\nYour current Collection and preferences stay in place.";}
  void Failure(Exception error){log.Add(error.ToString());title.Text="RESTORE COULDN'T FINISH";body.Text=error.Message.Length<205?error.Message:"The program files could not be restored.\nOpen the details to see what needs attention.";details.Visible=true;}
  void Start() {
   if(busy)return;
   BackupChoice choice=backups.SelectedItem as BackupChoice;
   string selected=automatic??(choice==null?null:choice.Info.Path);if(selected==null)return;
   if(Process.GetProcessesByName("Zune").Length!=0){body.Text="Please close Zune normally, then choose Restore.\nThe recovery tool will not close it for you.";return;}
   if(!CombinedEngine.Admin()){Elevate(selected);return;}
   busy=true;restore.Enabled=close.Enabled=backups.Enabled=false;details.Visible=false;title.Text="RESTORING ZUNE";Stage("Checking the selected backup...");
   BackgroundWorker worker=new BackgroundWorker();worker.DoWork+=delegate{CombinedEngine.Recover(context,manifest,selected,Stage);};
   worker.RunWorkerCompleted+=delegate(object sender,RunWorkerCompletedEventArgs e){busy=false;close.Enabled=true;if(e.Error!=null){Failure(e.Error);backups.Enabled=true;restore.Enabled=backups.SelectedItem!=null;}else{ExitCode=0;title.Text="ZUNE RESTORED";body.Text="Zune's previous program files have been restored.\nYour current Collection and preferences were kept.\nYou can open Zune from Start.";}};worker.RunWorkerAsync();
  }
  void Elevate(string selected) {
   busy=true;restore.Enabled=close.Enabled=backups.Enabled=false;Stage("Approve the Windows administrator prompt to continue.");
   try {
    string arguments="--elevated "+SetupIdentity.Quote(context.UserSid)+" "+SetupIdentity.Quote(context.UserRoot)+" "+SetupIdentity.Quote(context.ProgramRoot)+" "+SetupIdentity.Quote(Path.GetFileName(selected));
    Process child=Process.Start(new ProcessStartInfo(Application.ExecutablePath,arguments){UseShellExecute=true,Verb="runas"});Hide();
    BackgroundWorker wait=new BackgroundWorker();wait.DoWork+=delegate{child.WaitForExit();};wait.RunWorkerCompleted+=delegate{ExitCode=child.ExitCode;child.Dispose();busy=false;Close();};wait.RunWorkerAsync();
   }catch(Win32Exception error){busy=false;restore.Enabled=backups.Enabled=close.Enabled=true;if(error.NativeErrorCode==1223)body.Text="Windows approval was canceled.\nChoose Restore when you're ready.";else Failure(error);}
  }
  internal void Render(string output){CreateControl();using(Bitmap image=new Bitmap(Width,Height)){DrawToBitmap(image,new Rectangle(Point.Empty,Size));using(Graphics graphics=Graphics.FromImage(image))foreach(Control control in Controls){if(control==details)continue;using(Bitmap child=new Bitmap(control.Width,control.Height)){control.DrawToBitmap(child,new Rectangle(0,0,control.Width,control.Height));graphics.DrawImageUnscaled(child,control.Left,control.Top);}}image.Save(Path.Combine(output,"recovery.png"),System.Drawing.Imaging.ImageFormat.Png);}}
  protected override void Dispose(bool disposing){base.Dispose(disposing);if(disposing)foreach(Image image in images)image.Dispose();}
 }
}
