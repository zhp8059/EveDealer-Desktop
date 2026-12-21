using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using EveDealer.Core.Storage;

namespace EveDealer.Desktop.Views;

internal sealed class PlexWindow : Window
{
    readonly CharacterStore store;
    internal static event Action<CharacterStore,PlexReport>? Changed;

    internal static string VaultText(PlexAccount? account, double? price)
    {
        if (account == null) return "未分组";
        if (account.Vault is not long qty) return "未填写";
        var value = qty == 0 ? "0.00" : (price * qty)?.ToString("N2") ?? "缺价";
        return $"{qty:N0} 枚 / {value} ISK";
    }

    internal static string AccountText(PlexAccount? account, double? price)
    {
        if (account == null) return "伊甸币未分组 · 可按账号录入共享金库";
        var total = account.Total is long n ? $" · 账号合计 {n:N0} 枚 / {account.Value?.ToString("N2") ?? "缺价"} ISK" : "";
        return $"{account.Label} · 共享金库 {VaultText(account, price)}{total} · {account.Status} {Time(account.VaultTime)} · 金库未计入角色净值";
    }

    readonly DataGrid accounts = Table();
    readonly DataGrid pilots = Table();
    readonly TextBox label = new(){MaxLength=40,Width=145,Margin=new Thickness(4)};
    readonly TextBox amount = new(){Width=145,Margin=new Thickness(4)};
    readonly TextBlock quote = new(){TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,5,0,8)};
    readonly TextBlock message = new(){TextWrapping=TextWrapping.Wrap,Margin=new Thickness(2,4,0,0)};

    static DataGrid Table()=>new(){AutoGenerateColumns=false,IsReadOnly=true,SelectionMode=DataGridSelectionMode.Single,
        CanUserAddRows=false,HeadersVisibility=DataGridHeadersVisibility.Column};
    static string Time(long t)=>t==0?"—":DateTimeOffset.FromUnixTimeSeconds(t).LocalDateTime.ToString("MM-dd HH:mm");
    static string Qty(long? n)=>n?.ToString("N0")??"—";

    public PlexWindow(CharacterStore characters)
    {
        store=characters;
        Title="伊甸币 · 账号分组与金库核对";
        Width=Math.Min(940,SystemParameters.WorkArea.Width);
        Height=Math.Min(620,SystemParameters.WorkArea.Height);
        MinWidth=580;MinHeight=480;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty,"PanelBgBrush");
        SetResourceReference(ForegroundProperty,"TextPrimaryBrush");
        var root=new Grid{Margin=new Thickness(16)};
        var border=new Border{Child=root};
        border.SetResourceReference(BackgroundProperty,"PanelBgBrush");
        Content=border;
        void Row(UIElement element,bool fill=false)
        {
            Grid.SetRow(element,root.RowDefinitions.Count);
            root.RowDefinitions.Add(new(){Height=fill?new GridLength(1,GridUnitType.Star):GridLength.Auto});
            root.Children.Add(element);
        }
        static TextBlock Text(string s,bool title=false)=>new(){Text=s,VerticalAlignment=VerticalAlignment.Center,
            FontSize=title?16:13,FontWeight=title?FontWeights.SemiBold:FontWeights.Normal,Margin=new Thickness(2,4,6,4)};
        void ButtonFor(Panel panel,string title,Action act)
        {
            var btn=new Button{Content=title,Margin=new Thickness(3)};
            btn.Click+=(_,_)=>{try{act();}catch(Exception ex){message.Text=ex.Message;}};
            panel.Children.Add(btn);
        }
        static void Col(DataGrid grid,string title,string field,int width,string? sort=null)
            =>grid.Columns.Add(new DataGridTextColumn{Header=title,MinWidth=width,Width=new DataGridLength(width,DataGridLengthUnitType.Star),Binding=new Binding(field),SortMemberPath=sort??field});
        Row(Text("账号持有估算   /   仅汇总已分组角色与一份手动金库",true));
        Row(quote);
        Col(accounts,"账号标签","Label",124);
        Col(accounts,"实物 / 枚","PhysicalText",90,"Physical");
        Col(accounts,"金库 / 枚","VaultText",92,"Vault");
        Col(accounts,"估算 / 枚","TotalText",96,"Total");
        Col(accounts,"估算 / ISK","ValueText",182,"Value");
        Col(accounts,"核对时间","Checked",110,"Stamp");
        Col(accounts,"状态","Status",112);
        Row(accounts,true);
        var target=Text("先选择账号",true);
        target.MaxWidth=185;
        target.TextTrimming=TextTrimming.CharacterEllipsis;
        System.Windows.Automation.AutomationProperties.SetName(amount,"手动金库余额（枚）");
        System.Windows.Automation.AutomationProperties.SetName(label,"角色所属账号标签");
        PreviewKeyDown+=(_,e)=>{if(e.Key==System.Windows.Input.Key.Escape){e.Handled=true;Close();}};
        var vault=new WrapPanel{Margin=new Thickness(0,4,0,10)};
        vault.Children.Add(target);
        vault.Children.Add(Text("金库 / 枚"));
        vault.Children.Add(amount);
        ButtonFor(vault,"保存并确认",()=>Save(false));
        ButtonFor(vault,"清除余额",()=>Save(true));
        vault.Children.Add(Text("手动填写，0 表示已核对为零"));
        Row(vault);
        Row(Text("角色实物   /   ESI 资产快照",true));
        Col(pilots,"角色","Name",166);
        Col(pilots,"账号标签","Account",145);
        Col(pilots,"实物 / 枚","CountText",104,"Quantity");
        Col(pilots,"最近成功","Updated",125,"Stamp");
        Col(pilots,"同步状态","State",145);
        Row(pilots,true);
        var assign=new WrapPanel{Margin=new Thickness(0,5,0,0)};
        assign.Children.Add(Text("账号标签"));
        assign.Children.Add(label);
        ButtonFor(assign,"使用上表标签",()=>{
            if(accounts.SelectedItem is AccountRow a)label.Text=a.Label;
        });
        ButtonFor(assign,"分配所选角色",()=>Assign(false));
        ButtonFor(assign,"移出分组",()=>Assign(true));
        ButtonFor(assign,"重读缓存",()=>Reload());
        ButtonFor(assign,"关闭",Close);
        Row(assign);
        Row(message);
        accounts.SelectionChanged+=(_,_)=>{
            var row=accounts.SelectedItem as AccountRow;
            target.Text=row?.Label??"先选择账号";
            target.ToolTip=target.Text;
            amount.IsEnabled=row!=null;
            amount.Text=row?.Vault?.ToString(CultureInfo.InvariantCulture)??"";
            if(row!=null)accounts.ScrollIntoView(row);
        };
        pilots.SelectionChanged+=(_,_)=>
        {
            label.Text=(pilots.SelectedItem as PilotRow)?.Label??"";
            if (accounts.Items.OfType<AccountRow>().FirstOrDefault(a=>string.Equals(a.Label,label.Text,StringComparison.OrdinalIgnoreCase)) is {} match)
                accounts.SelectedItem=match;
        };
        Loaded+=(_,_)=>{try{Reload();}catch(Exception ex){message.Text=ex.Message;}};
    }

    sealed record AccountRow(PlexAccount A)
    {
        public string Label=>A.Label;
        public long? Physical=>A.Physical;
        public long? Vault=>A.Vault;
        public long? Total=>A.Total;
        public double? Value=>A.Value;
        public long Stamp=>A.VaultTime;
        public string PhysicalText=>Qty(Physical);
        public string VaultText=>Vault.HasValue?Qty(Vault):"未填写";
        public string TotalText=>Qty(Total);
        public string ValueText=>Total==null?"—":Value?.ToString("N2")??"缺价";
        public string Checked=>Time(Stamp);
        public string Status=>A.Status;
    }

    sealed record PilotRow(PlexPilot P)
    {
        public string Name=>P.Name;
        public string? Label=>P.Label;
        public string Account=>Label??"未分组";
        public long Stamp=>P.Stamp;
        public long? Quantity=>P.Quantity;
        public string CountText=>Qty(Quantity);
        public string Updated=>Time(Stamp);
        public string State=>P.Status+(!P.Ready && P.Quantity.HasValue?" · 旧缓存":"");
    }

    void Reload(string? account=null,long? id=null)
    {
        var data=store.ReadPlexAccounts();
        var rows=data.Accounts.Select(a=>new AccountRow(a)).ToList();
        var people=data.Pilots.Select(p=>new PilotRow(p)).ToList();
        quote.Text=$"全球最低卖价  {data.Price?.ToString("N2")??"缺价"} ISK    {Time(data.PriceTime)}    ·    金库需手动核对，账号估值不重复计入角色净值。";
        accounts.ItemsSource=rows;
        accounts.SelectedItem=rows.FirstOrDefault(a=>string.Equals(account,a.Label,StringComparison.OrdinalIgnoreCase))??rows.FirstOrDefault();

        pilots.ItemsSource=people;
        pilots.SelectedItem=people.FirstOrDefault(p=>p.P.Id==id)??people.FirstOrDefault();
        if(pilots.SelectedItem!=null)pilots.ScrollIntoView(pilots.SelectedItem);
        if (account!=null) accounts.SelectedItem=rows.FirstOrDefault(a=>string.Equals(account,a.Label,StringComparison.OrdinalIgnoreCase))??accounts.SelectedItem;
        Dispatcher.InvokeAsync(()=>{
            if(accounts.SelectedItem!=null)accounts.ScrollIntoView(accounts.SelectedItem);
        },System.Windows.Threading.DispatcherPriority.Loaded);
        message.Text="选择角色并分配本地标签。请勿填写登录凭据。数据不完整时只列明细。";
        if (id != null || account != null) Changed?.Invoke(store,data);
    }

    void Assign(bool remove)
    {
        if(pilots.SelectedItem is not PilotRow row)throw new ArgumentException("请先选择角色。");
        var target=remove?null:label.Text.Trim();
        store.AssignPlexAccount(row.P.Id,target);
        Reload(target??row.Label,row.P.Id);
    }

    void Save(bool clear)
    {
        if(accounts.SelectedItem is not AccountRow row)throw new ArgumentException("请先给角色分配标签，再选择上表账号。");
        long? qty=null;
        if(clear)
        {
            if(MessageBox.Show(this,$"清除「{row.Label}」的金库余额？保留角色分组。","核对金库",
                MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
        }
        else if(long.TryParse(amount.Text.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out var n))qty=n;
        else throw new ArgumentException("请填写非负整数，清空请用“清除余额”。");
        store.SaveVault(row.Label,qty);
        Reload(row.Label,(pilots.SelectedItem as PilotRow)?.P.Id);
        message.Text=clear?"余额已清除，角色分组保留。":$"已确认「{row.Label}」手动金库 {qty:N0} 枚。";
    }
}
