using System.Windows;
using System.Windows.Controls;
using EveDealer.Core.Services;

namespace EveDealer.Desktop.Views;

internal sealed partial class PilotHubView
{
    sealed record Envelope(Person User,PilotBriefing.Letter Mail,string From)
    {
        public bool Hidden;
        public bool Unread=Mail.is_read!=true;
        public IEnumerable<string> Labels=>(Mail.labels??[]).Select(id=>User.Info.Folders?.labels?.FirstOrDefault(l=>l.label_id==id)?.name
            ??id switch{1=>"收件箱",2=>"已发送",4=>"军团",8=>"联盟",_=>$"标签 {id}"});
        public override string ToString()=>$"{(Unread?"●":"○")}  {When(Mail.timestamp)}  ·  {From}  →  {User.Name}    {Mail.subject}";
    }

    void MailView(List<Envelope> mail)
    {
        var filters=Options(new[]{"全部邮件","未读","本页隐藏"}.Concat(mail.SelectMany(e=>e.Labels).Distinct()).ToArray());
        var search=Search("发件人或标题");
        var list=new ListBox{MinHeight=56,Height=168};
        var heading=Text("选择邮件读取正文",15,"SignalBrush");
        var content=new TextBox{IsReadOnly=true,TextWrapping=TextWrapping.Wrap,AcceptsReturn=true,MinHeight=90,
            VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Padding=new(10),Margin=new(3)};
        CancellationTokenSource? reading=null;
        bool loaded=false;
        void Render()
        {
            list.ItemsSource=mail.Where(x=>(filters.SelectedIndex switch
            {
                0=>!x.Hidden,1=>!x.Hidden&&x.Unread,2=>x.Hidden,_=>!x.Hidden&&x.Labels.Contains((string)filters.SelectedItem)
            })&&x.ToString().Contains(search.Text.Trim(),StringComparison.OrdinalIgnoreCase)).ToList();
            heading.Text=$"{list.Items.Count} 封   ·   {mail.Count(e=>e.Unread&&!e.Hidden)} 封未读   ·   时间 UTC，标记和隐藏仅本页有效";
        }
        void Draft(string kind)
        {
            var selected=list.SelectedItem as Envelope;
            if(kind!="写信" && (selected==null||!loaded)){heading.Text="请先点选邮件并等待读取完成。";return;}
            bool reply=kind.StartsWith("回复");
            string names=reply?selected!.From:"";
            if(kind=="回复全部")
            {
                var others=(selected!.Mail.recipients??[]).Where(x=>x.recipient_id!=selected.User.Id&&x.recipient_id!=selected.Mail.from)
                    .Select(x=>$"#{x.recipient_id}").Distinct();
                names=string.Join("，",others.Prepend(names));
            }
            var to=new TextBox{Text=names,Margin=new(4)};
            var title=new TextBox{Text=kind=="写信"?"":(reply?"Re: ":"Fw: ")+selected!.Mail.subject,Margin=new(4)};
            var text=new TextBox{Text=kind=="写信"?"":$"\n\n—— {selected!.From} · {When(selected.Mail.timestamp)} UTC ——\n{content.Text}",
                TextWrapping=TextWrapping.Wrap,AcceptsReturn=true,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,Margin=new(4)};
            var note=Text("本地临时草稿，关闭即清空。请复制后在游戏内发送。");
            var copy=ButtonOf("复制草稿",()=>
            {
                try {Clipboard.SetText($"收件人  {to.Text}\n主题  {title.Text}\n\n{text.Text}");note.Text="草稿已复制。";}
                catch(System.Runtime.InteropServices.COMException){note.Text="无法写入剪贴板，请选中文本复制。";}
            });
            var top=new StackPanel{Children={Text("收件人"),to,Text("主题"),title,note,copy}};
            DockPanel.SetDock(top,Dock.Top);
            var win=new Window{Owner=Window.GetWindow(this),Title=kind+" · 本地草稿",WindowStartupLocation=WindowStartupLocation.CenterOwner,
                Width=Math.Min(665,SystemParameters.WorkArea.Width),Height=Math.Min(515,SystemParameters.WorkArea.Height),
                Content=new DockPanel{Margin=new(9),Children={top,text}}};
            win.SetResourceReference(BackgroundProperty,"PanelBgBrush");
            win.ShowDialog();
        }

        var tools=new WrapPanel{Children={filters,Text("搜索"),search,ButtonOf("最新邮件",()=>Refresh(false))}};
        if(pilot!=null && mail.Count>0)tools.Children.Add(ButtonOf("更早邮件",()=>LoadPage(true,mail.Min(x=>x.Mail.mail_id))));
        var commands=new WrapPanel();
        foreach(var kind in new[]{"写信","回复","回复全部","转发"})commands.Children.Add(ButtonOf(kind,()=>Draft(kind)));
        commands.Children.Add(ButtonOf("切换已读",()=>{if(list.SelectedItem is Envelope e){e.Unread=!e.Unread;Render();}}));
        commands.Children.Add(ButtonOf("隐藏 / 恢复",()=>{if(list.SelectedItem is Envelope e){e.Hidden=!e.Hidden;Render();}}));
        var head=new StackPanel{Children={tools,list,commands,heading}};
        DockPanel.SetDock(head,Dock.Top);
        var root=new DockPanel{Children={head,content}};
        root.Unloaded+=(_,_)=>reading?.Cancel();
        list.SelectionChanged+=async (_,_) =>
        {
            reading?.Cancel();loaded=false;
            content.Clear();
            if(list.SelectedItem is not Envelope e)return;
            using var cts=new CancellationTokenSource();
            reading=cts;
            var ct=cts.Token;
            try
            {
                heading.Text=$"{e.From}   ·   {e.Mail.subject}   ·   正在读取…";
                var message=await Task.Run(async ()=>
                {
                    if(!s.Db.ListPilots(true).Any(x=>x.CharacterId==e.User.Id && x.Scopes.Split(' ').Contains(PilotBriefing.MailScope)))
                        throw new System.IO.InvalidDataException("请先为这个角色授权只读邮件。");
                    var token=await s.Sso.GetValidAccessTokenAsync(e.User.Id,ct);
                    return await PilotBriefing.Body(s.Esi,e.User.Id,e.Mail.mail_id,token,ct);
                },ct);
                ct.ThrowIfCancellationRequested();
                content.Text=message;
                heading.Text=$"{e.From}   ·   {e.Mail.subject}   ·   {When(e.Mail.timestamp)} UTC";
                loaded=true;
            }
            catch(OperationCanceledException) when(ct.IsCancellationRequested)
            {
                if(reading==cts && ReferenceEquals(list.SelectedItem,e))
                {
                    list.SelectedItem=null;
                    heading.Text="正文读取已取消，重新选择邮件即可读取。";
                }
            }
            catch(Exception) {if(!ct.IsCancellationRequested)heading.Text="正文读取失败，请检查该角色的邮件只读授权。";}
            finally{if(reading==cts)reading=null;}
        };
        filters.SelectionChanged+=(_,_)=>Render();
        search.TextChanged+=(_,_)=>Render();
        Render();
        body.Content=root;
    }
}
