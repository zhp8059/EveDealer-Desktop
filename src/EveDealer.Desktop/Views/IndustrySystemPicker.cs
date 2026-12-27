using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using EveDealer.Desktop.Services;
using EveDealer.Core.Models;
using MaoshaPort.Starmap;

namespace EveDealer.Desktop.Views;

internal sealed class IndustrySystemPicker : WrapPanel
{
    internal Action<string> ApplyScreenshotIndex { get; }
    internal int? ScreenshotVersion { get; private set; }

    // Format only the automatic display. Calculations keep the original rate on the control.
    private static string PercentText(IndustryIndex index) =>
        (100 * index.Rate).ToString("G15", CultureInfo.InvariantCulture);

    internal static void ShowIndex(TextBox box, IndustryIndex index)
    {
        box.Tag = index;
        box.Text = PercentText(index);
    }

    internal static StarSystem? Match(IEnumerable<StarSystem> systems,string input)
    {
        var key=input.Trim();
        if(key.Length==0)return null;
        var matches=systems.Where(s=>s.Id.ToString()==key || key.Equals(s.Name.Resolve(),StringComparison.OrdinalIgnoreCase)
            || key.Equals(s.Name.En,StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length==1?matches[0]:null;
    }

    internal IndustrySystemPicker(DesktopServices services,TextBox primary,TextBox? te=null,ComboBox? activity=null,bool invention=false)
    {
        var input=new ComboBox { Width=151,IsEditable=true,IsTextSearchEnabled=false,ToolTip="输入星系中英文全名或 ID，读取本地工业系数" };
        input.SetResourceReference(Control.TemplateProperty,"EditableList");
        System.Windows.Automation.AutomationProperties.SetName(input,"星系名称或 ID");
        Dealer.SystemSuggestions.Attach(this,input,services.Portal.Systems);
        var status=new TextBlock{Margin=new Thickness(8,4,0,2),TextWrapping=TextWrapping.Wrap};
        var save=new Button{Content="保存星系"};
        var remove=new Button{Content="删除星系"};
        Children.Add(new TextBlock{Text="星系  ",VerticalAlignment=VerticalAlignment.Center});
        Children.Add(input);Children.Add(save);Children.Add(remove);Children.Add(status);
        var favorites=services.Config.IndustrySystems ??= [];
        void Refresh()
        {
            if(input.Items.Cast<string>().SequenceEqual(favorites))return;
            string text=input.Text;
            input.ItemsSource=favorites.ToArray();
            input.Text=text;
        }
        Refresh();
        input.DropDownOpened+=(_,_)=>Refresh();
        int revision=0;
        bool applying=false;
        string manual=primary.Text,manualTe=te?.Text??"";
        var prior=primary.Tag as IndustryIndex;
        var priorTe=te?.Tag as IndustryIndex;
        void SetValues(string value,string time,IndustryIndex? source,IndustryIndex? timeSource=null,bool screenshot=false)
        {
            ScreenshotVersion=screenshot?services.IndustryStore.CostVersion:null;
            applying=true;
            try
            {
                primary.Tag=source;
                primary.Text=value;
                if(te!=null){te.Tag=timeSource;te.Text=time;}
            }
            finally{applying=false;}
        }
        ApplyScreenshotIndex=value=>{
            revision++;
            if(primary.Text==value)SetValues("","",null);
            SetValues(value,"",null,screenshot:true);
            status.Text="截图反推 · 仅试算";
        };
        void Edited(object sender,TextChangedEventArgs e)
        {
            if(applying)return;
            // A refresh can replace an ESI value while the picker stays open.
            if(sender is TextBox {Tag: IndustryIndex source} box && box.Text==PercentText(source))
            {
                if(input.Text.Trim().Length==0)
                {
                    if(box==primary){manual=box.Text;prior=source;}
                    else {manualTe=box.Text;priorTe=source;}
                }
                status.Text=source.Label;
                return;
            }
            ScreenshotVersion=null;
            revision++;
            manual=primary.Text;
            manualTe=te?.Text??"";
            if(sender==primary)primary.Tag=prior=null;
            if(sender==te && te!=null)te.Tag=priorTe=null;
            status.Text="手动指数";
        }
        primary.TextChanged+=Edited;
        if(te!=null)te.TextChanged+=Edited;
        status.Text=(primary.Tag as IndustryIndex)?.Label??"手动指数";
        async Task Lookup(bool persist)
        {
            int current=++revision;
            string key=input.Text.Trim();
            if(key.Length==0)
            {
                SetValues(manual,manualTe,prior,priorTe);
                status.Text=prior?.Label??"手动指数";
                return;
            }
            SetValues("","",null);
            status.Text="查询中";
            try
            {
                if(!persist)await Task.Delay(280);
                if(current!=revision || !IsLoaded)return;
                var atlas=await services.Portal.Atlas();
                if(current!=revision)return;
                var star=Match(atlas.Map.Systems,key);
                if(star==null){status.Text="未匹配唯一星系，请手填指数";return;}
                var name=star.Name.Resolve();
                if(activity?.SelectedIndex==1 && star.Security>=.45)
                {
                    status.Text="高安不可安装反应，仅可按手工参数试算";
                    return;
                }
                if(persist && !favorites.Contains(name))
                {
                    favorites.Add(name);
                    try{services.Config.Save(services.ConfigPath);}
                    catch{favorites.Remove(name);throw;}
                }
                if(persist)Refresh();
                string act=invention?"invention":te!=null?"researching_material_efficiency":activity?.SelectedIndex==1?"reaction":"manufacturing";
                var first=services.IndustryStore.Index((int)star.Id,act);
                var second=te==null?null:services.IndustryStore.Index((int)star.Id,"researching_time_efficiency");
                SetValues(PercentText(first),second==null?"":PercentText(second),first,second);
                status.Text=name+" · "+first.Label+(second==null?"":" · "+second.Label)+(favorites.Contains(name)?" · 已保存":"");
            }
            catch(Exception ex){if(current==revision)status.Text=ex.Message;}
        }
        Unloaded+=(_,_)=>revision++;
        int lastVersion=-1;
        Loaded+=async (_,_)=>{
            var version=services.IndustryStore.CostVersion;
            if(input.Text.Trim().Length!=0 && lastVersion!=version)await Lookup(false);
            if(IsLoaded)lastVersion=version;
        };
        input.AddHandler(TextBox.TextChangedEvent,new TextChangedEventHandler(async (_,_)=>await Lookup(false)));
        input.KeyDown+=async (_,e)=>{if(e.Key==Key.Enter){e.Handled=true;await Lookup(false);}};
        if(activity!=null)activity.SelectionChanged+=async (_,_)=>{
            if(input.Text.Trim().Length>0)await Lookup(false);
            else status.Text=(primary.Tag as IndustryIndex)?.Label??"手动指数";
        };
        save.Click+=async (_,_)=>await Lookup(true);
        remove.Click+=(_,_)=>{
            var saved=input.Text.Trim();
            if(!favorites.Remove(saved)){status.Text="请从下拉列表选择已保存的星系";return;}
            try{services.Config.Save(services.ConfigPath);input.Text="";Refresh();status.Text="已删除，使用手动指数";}
            catch(Exception ex){favorites.Add(saved);status.Text=ex.Message;}
        };
    }
}
