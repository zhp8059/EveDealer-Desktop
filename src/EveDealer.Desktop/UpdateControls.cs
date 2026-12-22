using System.Diagnostics;
using System.IO;
using System.Windows;

namespace EveDealer.Desktop;

public partial class MainWindow
{
    private readonly CancellationTokenSource _updateCheck=new();
    private ReleaseUpdate? _pendingUpdate;

    private async Task CheckStartupUpdate()
    {
        if(SuppressStartupAutomation || _closing)return;
        try
        {
            var release=await ReleaseUpdate.Check(_updateCheck.Token);
            if(release==null || _closing || _updateCheck.IsCancellationRequested)return;
            UpdateButton.Content="新版本 "+release.Version;
            UpdateButton.ToolTip="查看并安装 GitHub 发布的新版本";
            UpdateButton.Visibility=Visibility.Visible;
            _pendingUpdate=release;
            await OfferPendingUpdate();
        }
        catch(OperationCanceledException) when(_updateCheck.IsCancellationRequested){}
        catch(Exception ex){UpdateButton.ToolTip=ex.Message;}
    }

    private async Task OfferPendingUpdate()
    {
        if(_pendingUpdate is not {} release || _closing || !IsActive || WindowState==WindowState.Minimized || _activeCts!=null || _startupCts!=null)return;
        _pendingUpdate=null;
        await UpdateAsync(false,release);
    }

    private async void OnCheckUpdate(object sender,RoutedEventArgs e)=>await UpdateAsync(false);
    internal async Task UpdateAsync(bool rollback,ReleaseUpdate? detected=null)
    {
        var ticket=Guid.NewGuid();
        string stage=Installer.Stage(Installer.Current,ticket);
        bool restart=false;
        try
        {
            await RunTaskAsync(rollback?"回滚":"检查更新",async (progress,ct)=>
            {
                _pendingUpdate=null;
                _updateCheck.Cancel();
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
    }
}
