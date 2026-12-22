using System.Diagnostics;
using System.IO;
using System.Windows;

namespace EveDealer.Desktop;

public partial class MainWindow
{
    private readonly CancellationTokenSource _updateCheck=new();
    private async Task CheckStartupUpdate()
    {
        if(SuppressStartupAutomation || _closing)return;
        try
        {
            var release=await ReleaseUpdate.Check(_updateCheck.Token);
            if(release==null || _closing)return;
            UpdateButton.Content="新版本 "+release.Version;
            UpdateButton.Visibility=Visibility.Visible;
        }
        catch(Exception ex){UpdateButton.ToolTip=ex.Message;}
    }
    private async void OnCheckUpdate(object sender,RoutedEventArgs e)=>await UpdateAsync(false);
    internal async Task UpdateAsync(bool rollback)
    {
        var ticket=Guid.NewGuid();
        string stage=Installer.Stage(Installer.Current,ticket);
        bool restart=false;
        try
        {
            await RunTaskAsync(rollback?"回滚":"检查更新",async (progress,ct)=>
            {
                string hash;
                if(rollback)
                {
                    if(!File.Exists(Installer.Backup))throw new IOException("当前目录没有上一版备份。");
                    hash=(await File.ReadAllTextAsync(Installer.Backup+".sha256",ct)).Trim();
                    await Task.Run(()=>File.Copy(Installer.Backup,stage),ct);
                }
                else
                {
                    var release=await ReleaseUpdate.Check(ct);
                    if(release==null){progress.Report(("已是最新版本",100));return;}
                    if(MessageBox.Show(this,$"下载 v{release.Version}（{release.Size/1048576d:N1} MB）并验证签名？",
                        "发现新版本",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;
                    hash=release.Hash;
                    await Task.Run(()=>release.Download(stage,progress,ct),ct);
                    var version=FileVersionInfo.GetVersionInfo(stage).ProductVersion?.Split('+')[0];
                    if(version!=release.Version)throw new InvalidDataException("程序版本与发布标签不符。");
                }
                progress.Report(("正在校验 SHA-256 与发布者签名…",100));
                await Task.Run(()=>Installer.Verify(Installer.Current,stage,hash),ct);
                ct.ThrowIfCancellationRequested();
                string action=rollback?"回滚到上一版":"安装新版本";
                if(MessageBox.Show(this,$"验证通过。现在退出并{action}？请先保存工作。更新将保留上一个可执行文件和本地数据。",action,
                    MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)
                { progress.Report(("已取消安装",100));return; }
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
