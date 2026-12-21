using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using EveDealer.Desktop.Services;
using MaoshaPort.Starmap;

namespace EveDealer.Desktop.Views;

internal sealed class IndustrySystemPicker : WrapPanel
{
    internal static StarSystem? Match(IEnumerable<StarSystem> systems,string input)
    {
        var key=input.Trim();
        if(key.Length==0)return null;
        var matches=systems.Where(s=>s.Id.ToString()==key || key.Equals(s.Name.Resolve(),StringComparison.OrdinalIgnoreCase)
            || key.Equals(s.Name.En,StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length==1?matches[0]:null;
    }

    internal IndustrySystemPicker(DesktopServices services,TextBox primary,TextBox? te=null,ComboBox? activity=null)
    {
        var input=new ComboBox { Width=151,IsEditable=true,IsTextSearchEnabled=false,ToolTip="输入星系中英文全名或 ID，读取本地工业系数" };
        var status=new TextBlock{Margin=new Thickness(8,4,0,2),TextWrapping=TextWrapping.Wrap};
        var save=new Button{Content="保存星系"};
        var remove=new Button{Content="删除星系"};
        Children.Add(new TextBlock{Text="星系  ",VerticalAlignment=VerticalAlignment.Center});
        Children.Add(input);Children.Add(save);Children.Add(remove);Children.Add(status);
        var favorites=services.Config.IndustrySystems ??= [];
        void Refresh()
        {
            string text=input.Text;
            input.ItemsSource=favorites.ToArray();
            input.Text=text;
        }
        input.DropDownOpened+=(_,_)=>Refresh();
        int revision=0;
        async Task Lookup(bool persist)
        {
            int current=++revision;
            string key=input.Text.Trim();
            if(key.Length==0){status.Text="手动指数";return;}
            try
            {
                if(!persist)await Task.Delay(280);
                if(current!=revision)return;
                var atlas=await services.Portal.Atlas();
                if(current!=revision)return;
                var star=Match(atlas.Map.Systems,key);
                if(star==null){status.Text="未匹配唯一星系，仍使用框内指数";return;}
                var name=star.Name.Resolve();
                if(persist && !favorites.Contains(name))
                {
                    favorites.Add(name);
                    services.Config.Save(services.ConfigPath);
                }
                var sample=services.IndustryStore.CostSamples((int)star.Id).LastOrDefault();
                if(sample.Values==null || sample.Values[activity?.SelectedIndex==1?5:te==null?0:1] is not double index ||
                    te!=null && !sample.Values[2].HasValue)
                {
                    status.Text=$"{name} 暂无系数，请扫描工业系数或手填";return;
                }
                string Percent(double n)=>(100*n).ToString("0.######",CultureInfo.InvariantCulture);
                primary.Text=Percent(index);
                if(te!=null)te.Text=Percent(sample.Values[2]!.Value);
                status.Text=$"{name} · {DateTimeOffset.FromUnixTimeSeconds(sample.Stamp).LocalDateTime:g}"+(favorites.Contains(name)?" · 已保存":"");
            }
            catch(Exception ex){if(current==revision)status.Text=ex.Message;}
        }
        input.AddHandler(TextBox.TextChangedEvent,new TextChangedEventHandler(async (_,_)=>await Lookup(false)));
        input.PreviewKeyDown+=async (_,e)=>{if(e.Key==Key.Enter){e.Handled=true;await Lookup(false);}};
        if(activity!=null)activity.SelectionChanged+=async (_,_)=>await Lookup(false);
        save.Click+=async (_,_)=>await Lookup(true);
        remove.Click+=(_,_)=>{
            if(!favorites.Remove(input.Text.Trim())){status.Text="请从下拉列表选择已保存的星系";return;}
            try{services.Config.Save(services.ConfigPath);input.Text="";Refresh();status.Text="已删除，仍使用框内指数";}
            catch(Exception ex){status.Text=ex.Message;}
        };
    }
}
