namespace Dealer.TQ;

public static class MarketDirectory
{
    internal static FrameworkElement Quotes(Context c,Action<int> open)
    {
        var db=c.Db;
        var filter=new TextBox {ToolTip="按中英文名称、市场分组或 Type ID 筛选，回车查询物品"};
        System.Windows.Automation.AutomationProperties.SetName(filter,"筛选市场目录");
        var tree=new TreeView{HorizontalContentAlignment=HorizontalAlignment.Stretch};
        var names=StringComparer.Create(CultureInfo.GetCultureInfo("zh-CN"),true);
        var nested=db.MarketTree.OrderBy(x=>char.IsAsciiLetterOrDigit(x.Value.Name[0])?0:1)
            .ThenBy(x=>x.Value.Name,names).ThenBy(x=>x.Key).ToLookup(x=>x.Value.Parent,x=>x.Key);
        var market=db.MarketGroup.Where(x=>db.Items.GetValueOrDefault(x.Key)?.Listed==true).ToLookup(x=>x.Value,x=>x.Key);
        var counts=new Dictionary<int,int>();var samples=new Dictionary<int,int>();
        foreach(var entry in market){
            int id=entry.Key,sample=entry.Min();
            for(int i=0;i<64 && id!=0 && db.MarketTree.TryGetValue(id,out var group);i++,id=group.Parent){
                counts[id]=counts.GetValueOrDefault(id)+entry.Count();
                if(!samples.TryGetValue(id,out var old)||sample<old)samples[id]=sample;
            }
        }
        void Page(ItemsControl parent,int[] ids,int start=0)
        {
            int stop=Math.Min(start+80,ids.Length);
            foreach(var key in ids[start..stop]){
                var item=db.Items[key];
                var row=new TreeViewItem{Tag=key,Header=TypeCell(db,key),Padding=new(1),ToolTip=$"{item.Name} · {item.En} · {key}"};
                System.Windows.Automation.AutomationProperties.SetName(row,item.Name);
                row.MouseDoubleClick+=(_,e)=>{e.Handled=true;open(key);};
                row.KeyDown+=(_,e)=>{if(e.Key==System.Windows.Input.Key.Enter){e.Handled=true;open(key);}};
                parent.Items.Add(row);
            }
            if(stop==ids.Length)return;
            var more=new Button{Content=$"更多物品   {stop:N0} / {ids.Length:N0}",Padding=new(6,2,6,2)};
            more.Click+=(_,_)=>{parent.Items.Remove(more);Page(parent,ids,stop);};
            parent.Items.Add(more);
        }
        int[] hits=[];
        void Search()
        {
            tree.Items.Clear();
            var key=filter.Text.Trim();
            var included=new HashSet<int>();
            bool Matches(int id)=>db.MarketTree[id].Name.Contains(key,StringComparison.OrdinalIgnoreCase) ||
                c.GroupMeta?.Invoke(id).English.Contains(key,StringComparison.OrdinalIgnoreCase)==true;
            bool Keep(int id)
            {
                if(!counts.ContainsKey(id))return false;
                bool keep=Matches(id);
                if(!keep)foreach(var child in nested[id])keep|=Keep(child);
                if(keep)included.Add(id);
                return keep;
            }
            TreeViewItem Make(int id,int root,string path,bool filtering)
            {
                var title=db.MarketTree[id].Name;
                path=path==""?title:path+" / "+title;
                var icon=Icon(id,root,c.GroupMeta?.Invoke(id).Icon??0,samples[id],c.ItemIcon);
                var row=Row(title,$"{path}  ·  {counts[id]:N0} 个物品",db.MarketTree[id],icon);
                var expand=filtering && !Matches(id);
                row.Items.Add("…");
                row.Expanded+=(_,e)=>{
                    if(e.OriginalSource!=row || row.Items.Count==0 || row.Items[0] is not string)return;
                    row.Items.Clear();
                    foreach(int child in nested[id].Where(x=>counts.ContainsKey(x)&&(!expand||included.Contains(x))))
                        row.Items.Add(Make(child,root,path,expand));
                    if(!expand)Page(row,market[id].OrderBy(db.Name,names).ThenBy(x=>x).ToArray());
                };
                row.Collapsed+=(_,e)=>{if(e.OriginalSource==row){row.Items.Clear();row.Items.Add("…");}};
                row.IsExpanded=expand;
                return row;
            }
            foreach(int root in nested[0].Where(Keep))tree.Items.Add(Make(root,root,"",key.Length>0));
            hits=key==""?[]:db.Search(key).Select(x=>x.Id).ToArray();
            if(hits.Length>0)Page(tree,hits);
            if(tree.Items.Count==0)tree.Items.Add("没有匹配的市场目录或物品");
        }
        filter.KeyDown+=(_,e)=>{
            if(e.Key==System.Windows.Input.Key.Enter && hits.Length>0){e.Handled=true;open(hits[0]);}
        };
        var pane=Pane(tree,filter,Search,()=>{
            tree.Items.Clear();hits=db.Items.Values.Where(x=>x.Listed).Select(x=>x.Id).Order().ToArray();
            Page(tree,hits);
        },Search);
        // Use the same application styles as the item browser inside the module's local theme.
        foreach(var control in new[]{typeof(Button),typeof(TextBox)})
            if(Application.Current?.TryFindResource(control) is Style style)pane.Resources[control]=style;
        Search();
        return pane;
    }

    public static Grid Pane(TreeView _categoryTree,TextBox _filter,Action show,Action allItems,Action? collapse=null)
    {
        VirtualizingStackPanel.SetIsVirtualizing(_categoryTree,true);
        VirtualizingStackPanel.SetVirtualizationMode(_categoryTree,VirtualizationMode.Recycling);
        VirtualizingPanel.SetCacheLength(_categoryTree, new VirtualizationCacheLength(0));
        ScrollViewer.SetCanContentScroll(_categoryTree,true);

        _filter.ToolTip??="按中英文筛选市场目录";
        _filter.Margin=new(0,0,0,6);
        _categoryTree.BorderThickness=new(1);_categoryTree.Padding=new(2);
        var leftGrid = new Grid();
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var fold=new Button { Content="全部收起",Padding=new(6,2,6,2),Margin=new(0,0,0,5) };
        fold.Click+=(_,_)=>{
            _filter.Clear();
            foreach(var row in _categoryTree.Items.OfType<TreeViewItem>())row.IsExpanded=false;
            collapse?.Invoke();
        };
        var all=new Button { Content="全部物品",ToolTip="显示全部物品",Padding=new(6,2,6,2),Margin=new(0,0,4,5) };
        all.Click+=(_,_)=>{
            _filter.Clear();
            if(_categoryTree.SelectedItem is TreeViewItem selected)selected.IsSelected=false;
            allItems();
        };
        var title=new DockPanel { Children={fold,all,new TextBlock {Text="市场目录",FontWeight=FontWeights.SemiBold,Margin=new(4)}} };
        DockPanel.SetDock(fold,Dock.Right);
        DockPanel.SetDock(all,Dock.Right);
        var label=new Label{Content="筛选",Target=_filter,Padding=new(2,4,6,2)};
        label.SetResourceReference(Control.ForegroundProperty,"TextPrimaryBrush");
        var header=new StackPanel {Children={title,new DockPanel{Children={label,_filter}}}};
        _filter.TextChanged+=(_,_)=>show();
        Grid.SetRow(header, 0);
        leftGrid.Children.Add(header);

        _categoryTree.SetResourceReference(Control.BackgroundProperty, "PanelBgBrush");
        _categoryTree.SetResourceReference(Control.BorderBrushProperty, "BorderBrushMain");
        ScrollViewer.SetHorizontalScrollBarVisibility(_categoryTree,ScrollBarVisibility.Disabled);
        Grid.SetRow(_categoryTree, 1);
        leftGrid.Children.Add(_categoryTree);

        return leftGrid;
    }

    private static readonly Geometry SkinIcon=(Geometry)Geometry.Parse("M4 0 H16 L12 6 H0 Z M5 8 H13 L15 5 H18 L14 11 H3 Z").GetAsFrozen();
    private static readonly Geometry FolderIcon=(Geometry)Geometry.Parse("M0 2 H6 L8 4 H16 V14 H0 Z").GetAsFrozen();

    public static FrameworkElement Icon(int id,int root,int type,int sample,Func<int,ImageSource?>? iconLoader)
    {
        var icon=type>0 ? iconLoader?.Invoke(type) : null;
        if(id!=1659 && root!=1954)icon??=iconLoader?.Invoke(sample);
        if(icon!=null)return new Image{Width=14,Height=14,Source=icon,Stretch=Stretch.Uniform};
        if(iconLoader==null && root!=1954 && id!=1659 && sample>0)return TypeImage(type>0?type:sample,14);
        // The local item pack does not include individual ship SKINs.
        var glyph=new System.Windows.Shapes.Path {Width=13,Height=12,Stretch=Stretch.Uniform,
            Data=root==1954 ? SkinIcon : FolderIcon};
        glyph.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,"TextMutedBrush");
        return glyph;
    }

    public static TreeViewItem Row(string name,string tip,object tag,FrameworkElement image,Action? onReselect=null)
    {
        image.Margin=new(0,0,5,0);
        var header=new DockPanel {LastChildFill=true,Background=Brushes.Transparent};
        header.Children.Add(image);
        var label=new TextBlock {Text=name,VerticalAlignment=VerticalAlignment.Center,
            TextTrimming=TextTrimming.CharacterEllipsis};
        header.Children.Add(label);
        var row=new TreeViewItem {Header=header,Tag=tag,ToolTip=tip,
            Padding=new(2,2,4,2),HorizontalContentAlignment=HorizontalAlignment.Stretch};
        row.Selected+=(_,e)=>{if(e.OriginalSource==row)label.SetResourceReference(TextBlock.ForegroundProperty,SystemColors.HighlightTextBrushKey);};
        row.Unselected+=(_,e)=>{if(e.OriginalSource==row)label.ClearValue(TextBlock.ForegroundProperty);};
        System.Windows.Automation.AutomationProperties.SetName(row,name);
        header.PreviewMouseLeftButtonDown+=(_,e)=>{
            e.Handled=true;
            if(e.ClickCount!=1)return;
            bool reselect=row.IsSelected;
            row.Focus();
            row.IsSelected=true;
            if(reselect)onReselect?.Invoke();
            if(row.HasItems)row.IsExpanded=!row.IsExpanded;
        };
        return row;
    }
}
