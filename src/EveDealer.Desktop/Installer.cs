using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;

namespace EveDealer.Desktop;

internal static class Installer
{
    internal static readonly string Current=Environment.ProcessPath!;
    // A single-file app has no assembly path. Never try to replace dotnet.exe or a development apphost.
#pragma warning disable IL3000
    internal static bool SingleFile=>string.IsNullOrEmpty(typeof(Installer).Assembly.Location);
#pragma warning restore IL3000
    internal static string Backup=>Current+".previous.exe";
    internal static string Digest(string path)
    {
        using var file=File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }
    internal static void Verify(string staged,string expected,string? version=null)
    {
        using var package=File.OpenRead(staged);
        if(Convert.ToHexString(SHA256.HashData(package))!=expected)throw new InvalidDataException("安装文件已变更。");
        var info=FileVersionInfo.GetVersionInfo(staged);
        if(info.ProductName!="EveDealer.Desktop" || string.IsNullOrWhiteSpace(info.ProductVersion) ||
            (version!=null && info.ProductVersion.Split('+')[0]!=version))
            throw new InvalidDataException("程序标识或版本与发布信息不符。");
    }
    internal static string Stage(string current,Guid ticket)=>current+"."+ticket.ToString("N")+".install.exe";
    internal static async Task Start(Guid ticket,string hash,CancellationToken ct)
    {
        var stage=Stage(Current,ticket);
        using var ready=new EventWaitHandle(false,EventResetMode.ManualReset,"Local\\EveDealer-"+ticket.ToString("N"));
        using var locked=File.OpenRead(stage);
        await Task.Run(()=>Verify(stage,hash),ct);
        ct.ThrowIfCancellationRequested();
        using var installer=Process.Start(new ProcessStartInfo(stage){UseShellExecute=false,CreateNoWindow=true,
            WorkingDirectory=Path.GetDirectoryName(Current)!,ArgumentList={"--apply-update",Environment.ProcessId.ToString(),ticket.ToString("N"),hash}})
            ??throw new IOException("无法启动更新器。");
        if(!await Task.Run(()=>ready.WaitOne(15000)))throw new IOException("更新器未就绪，已保留当前程序。");
    }

    internal static void ReplaceAndStart(string path,string temp,Func<bool> start)
    {
        var backup=path+".previous.exe";
        var oldHash=Digest(path);
        File.Replace(temp,path,backup);
        try
        {
            File.WriteAllText(backup+".sha256",oldHash);
            if (!start()) return;
        }
        catch
        {
            if(Digest(backup)!=oldHash)throw new InvalidDataException("回滚备份已变更，已停止自动恢复。");
            File.Replace(backup,path,null);
            throw;
        }
        // Cleanup must never roll back a running, verified replacement.
        try
        {
            if (File.ReadAllText(backup+".sha256")!=oldHash || Digest(backup)!=oldHash) return;
            File.Delete(backup);
            File.Delete(backup+".sha256");
        }
        catch(IOException){}catch(UnauthorizedAccessException){}
    }

    internal static void ConfirmStartup(string[] args)
    {
        if (args is ["--updated",var ticket] && Guid.TryParseExact(ticket,"N",out _)
            && EventWaitHandle.TryOpenExisting(@"Local\EveDealer-"+ticket,out var ready))
        {
            using (ready) ready.Set();
        }
    }

    // Separate process, before WPF and SQLite initialization. Never accept a destination path from the command line.
    internal static int Install(string[] args)
    {
        try
        {
            if(args.Length!=4 || !int.TryParse(args[1],out int pid) || !Guid.TryParseExact(args[2],"N",out var ticket))return 1;
            using var parent=Process.GetProcessById(pid);
            string path=parent.MainModule!.FileName;
            if(!Stage(path,ticket).Equals(Current,StringComparison.OrdinalIgnoreCase))return 1;
            using var ready=EventWaitHandle.OpenExisting("Local\\EveDealer-"+args[2]);
            ready.Set();
            if(!parent.WaitForExit(90000))return 1;
            ready.Reset();
            var backup=path+".previous.exe";
            var temp=Current+".tmp.exe";
            var directory=Path.GetDirectoryName(path)!;
            var original=Digest(path);
            try
            {
                File.Copy(Current,temp);
                Verify(temp,args[3]);
                if(File.Exists(backup))Verify(backup,File.ReadAllText(backup+".sha256"));
                ReplaceAndStart(path,temp,()=>
                {
                    using var locked=File.OpenRead(path);
                    Verify(path,args[3]);
                    using var app=Process.Start(new ProcessStartInfo(path){UseShellExecute=false,WorkingDirectory=directory,
                        ArgumentList={"--updated",args[2]}})??throw new IOException("启动失败");
                    if(app.WaitForExit(5000) && app.ExitCode!=0)throw new IOException("新版本启动失败");
                    return ready.WaitOne(10000);
                });
                return 0;
            }
            catch(Exception e)
            {
                File.WriteAllText(path+".update-error.txt",e.Message);
                if(Digest(path)==original)Process.Start(new ProcessStartInfo(path){UseShellExecute=false,WorkingDirectory=directory});
                return 2;
            }
        }
        catch(Exception){return 1;}
    }

    internal static async Task CleanStage(Guid ticket)
    {
        var stage=Stage(Current,ticket);
        try
        {
            if(!File.Exists(stage) || await Task.Run(()=>Digest(Current)!=Digest(stage)))return;
            for(int i=0;i<20;i++)
            {
                await Task.Delay(1000);
                try {File.Delete(stage);return;}catch(IOException){}catch(UnauthorizedAccessException){}
            }
        }
        catch(IOException){}catch(UnauthorizedAccessException){}
    }
}
