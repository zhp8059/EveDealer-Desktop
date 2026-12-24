using System.Diagnostics;
using System.IO;
using System.Windows;

namespace EveDealer.Desktop;

public partial class MainWindow
{
    private readonly CancellationTokenSource _updateCheck=new();
    private bool _startupStarted, _awaitingUpdate;

    internal async Task StartAfterUpdateAsync(Func<CancellationToken,Task<ReleaseUpdate?>> check,
        Func<ReleaseUpdate,Task<bool>> offer,Func<Task> sync)
    {
        if(_startupStarted || SuppressStartupAutomation || _closing)return;
        _startupStarted=_awaitingUpdate=true;
        TopBar.IsEnabled=WorkspaceArea.IsEnabled=UpdateButton.IsEnabled=false;
        var previous=TaskLabel.Text;
        TaskLabel.Text="正在检查更新，数据同步已暂停…";
        try
        {
            ReleaseUpdate? release;
            try {release=await check(_updateCheck.Token);}
            catch(OperationCanceledException) when(_closing){return;}
            catch(Exception ex){UpdateButton.ToolTip=ex.Message;release=null;}
            if(_closing)return;
            TaskLabel.Text=previous;
            if(release!=null)
            {
                UpdateButton.Content="新版本 "+release.Version;
                UpdateButton.ToolTip="查看并安装 GitHub 发布的新版本";
                UpdateButton.Visibility=Visibility.Visible;
                TaskLabel.Text="发现新版本，等待选择，数据同步已暂停。";
                if(await offer(release))return;
            }
        }
        finally
        {
            _awaitingUpdate=false;
            if(!_closing)TopBar.IsEnabled=WorkspaceArea.IsEnabled=UpdateButton.IsEnabled=true;
        }
        if(!_closing)await sync();
    }

    private async void OnCheckUpdate(object sender,RoutedEventArgs e)=>await UpdateAsync(false);
    internal async Task<bool> UpdateAsync(bool rollback,ReleaseUpdate? detected=null)
    {
        var ticket=Guid.NewGuid();
        string stage=Installer.Stage(Installer.Current,ticket);
        bool restart=false;
        try
        {
            await RunTaskAsync(rollback?"回滚":"检查更新",async (progress,ct)=>
            {
                string hash;
                string? version=null;
                if(rollback)
                {
                    if(!Installer.SingleFile)throw new InvalidOperationException("只有单文件运行包支持回滚。");
                    if(!File.Exists(Installer.Backup))throw new IOException("当前目录没有上一版备份。");
                    if(MessageBox.Show(this,"保存工作后退出并回滚到上一版？本地数据将保留。","回滚上一版",
                        MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)
                    {progress.Report(("已取消回滚",0));return;}
                    hash=(await File.ReadAllTextAsync(Installer.Backup+".sha256",ct)).Trim();
                    await Task.Run(()=>File.Copy(Installer.Backup,stage),ct);
                }
                else
                {
                    var release=detected??await ReleaseUpdate.Check(ct);
                    if(release==null){progress.Report(("已是最新版本",100));return;}
                    ct.ThrowIfCancellationRequested();
                    if(_closing)return;
                    var prompt=$"当前 {App.VersionLabel}，发现 v{release.Version}（{release.Size/1048576d:N1} MiB）。\n\n"+
                        (Installer.SingleFile
                            ? "是否从 GitHub 下载并更新？\n\n校验 SHA-256 和程序版本后将自动退出并重启。启动成功后清理旧版程序，保留本地数据。请先保存工作并另行备份。"
                            : "当前从开发目录运行。是否打开 GitHub 发布页下载单文件运行包？");
                    if(_awaitingUpdate)prompt+="\n\n数据同步已暂停。选择“否”将继续启动同步。";
                    if(MessageBox.Show(this,prompt,"发现新版本",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)
                    {progress.Report(("暂不更新",0));return;}
                    if(!Installer.SingleFile)
                    {
                        Process.Start(new ProcessStartInfo(release.Page.AbsoluteUri){UseShellExecute=true});
                        return;
                    }
                    version=release.Version;
                    hash=await Task.Run(()=>release.Download(stage,progress,ct),ct);
                }
                progress.Report(("正在校验程序版本与 SHA-256…",100));
                await Task.Run(()=>Installer.Verify(stage,hash,version),ct);
                ct.ThrowIfCancellationRequested();
                if(_closing)return;
                await Installer.Start(ticket,hash,ct);
                restart=true;
            });
        }
        finally
        {
            if(restart)Application.Current.Shutdown();
            else
            {
                try { File.Delete(stage); }
                catch(IOException){}catch(UnauthorizedAccessException){}
            }
        }
        return restart;
    }
}
