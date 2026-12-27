using System.Windows;
using System.Windows.Controls;
using EveDealer.Core.Networking;
using static EveDealer.Core.Services.PilotReads;

namespace EveDealer.Desktop.Views;

internal sealed partial class PilotDataView
{
    internal sealed record ContractRow
    {
        internal required Contract Entry {get;init;}
        internal required long[] Readers {get;init;}
        internal bool Issuer {get;init;}
        internal bool Contractor {get;init;}
        public long 合同ID=>Entry.contract_id;
        public string? 标题=>Entry.title;
        public string 类型=>Entry.type switch{"auction"=>"拍卖","courier"=>"快递","item_exchange"=>"物品交换","loan"=>"贷款",_=>Entry.type};
        public string 状态=>Status(Entry.status);
        public string 提醒=>Entry.Reminder(DateTimeOffset.UtcNow,Issuer,Contractor);
        public DateTime? 接单截止UTC=>Entry.date_expired==default?null:Entry.date_expired.UtcDateTime;
        public DateTime? 交付截止UTC=>Entry.DeliveryDeadline?.UtcDateTime;
        public required string 方向 {get;init;}
        public required string 关联角色 {get;init;}
        public required string 发布人 {get;init;}
        public required string 发布军团 {get;init;}
        public required string 接受者 {get;init;}
        public required string 指派人 {get;init;}
        public required string 起点 {get;init;}
        public required string 终点 {get;init;}
        public decimal? 标价ISK=>Entry.price;
        public decimal? 奖励ISK=>Entry.reward;
        public decimal? 保证金ISK=>Entry.collateral;
        public decimal? 一口价ISK=>Entry.buyout;
        public DateTime 发布时间UTC=>Entry.date_issued.UtcDateTime;
        public long 发布人ID=>Entry.issuer_id;
        public long 发布军团ID=>Entry.issuer_corporation_id;
        public long 接受者ID=>Entry.acceptor_id;
        public long 指派人ID=>Entry.assignee_id;
        public long 起点ID=>Entry.start_location_id;
        public long 终点ID=>Entry.end_location_id;

        internal bool Matches(string? state,IReadOnlySet<long> bids)=>state switch
        {
            null or "全部状态"=>true,
            "请关注"=>提醒!="",
            "已逾期"=>Entry.Overdue(DateTimeOffset.UtcNow)!="",
            "出价者"=>bids.Contains(合同ID),
            _=>Entry.Stage==state
        };
    }

    internal static ContractRow[] ContractRows(IEnumerable<(long Id,string Name,Contract Contract)> entries,
        Dictionary<long,string> parties,long? org)
    {
        string Label(long key)=>Entity(parties,key);
        return entries.GroupBy(x=>x.Contract.contract_id).OrderByDescending(g=>g.First().Contract.date_issued).Select(group=>
        {
            // 不同角色的快照可能跨过接单或结算时刻，较早阶段不能覆盖后续状态。
            var c=group.Select(x=>x.Contract).MaxBy(x=>x.status switch
            {
                "finished_issuer" or "finished_contractor"=>3,
                _=>x.Stage switch {"已结束"=>4,"正在进行"=>2,"未决"=>1,_=>0}
            })!;
            var readers=group.Select(x=>x.Id).Distinct().ToArray();
            bool Ours(long id)=>org.HasValue?id==org:readers.Contains(id);
            var issuer=org.HasValue?c.for_corporation && Ours(c.issuer_corporation_id):Ours(c.issuer_id);
            var accepted=Ours(c.acceptor_id);
            var assigned=Ours(c.assignee_id);
            return new ContractRow
            {
                Entry=c,Readers=readers,Issuer=issuer,Contractor=accepted || (c.acceptor_id<=0 && assigned),
                方向=org.HasValue?string.Join("、",new[]{issuer?"发布":null,accepted?"接受":null,assigned?"指派":null}.OfType<string>()):
                    issuer?(assigned||accepted?"发出、收到":"发出"):assigned||accepted?"收到":"相关",
                关联角色=string.Join("、",group.Select(x=>x.Name).Distinct()),
                发布人=Label(c.issuer_id),发布军团=Label(c.issuer_corporation_id),接受者=Label(c.acceptor_id),
                指派人=Label(c.assignee_id),起点=Label(c.start_location_id),终点=Label(c.end_location_id)
            };
        }).ToArray();
    }

    static ContractRow[] CorpRows(List<Contract> list,Dictionary<long,string> names,long org,long id)=>
        ContractRows(list.Select(c=>(id,Entity(names,id),c)),names,org);

    internal void BindPersonal(ContractRow[] rows,string summary)
    {
        BindRows(rows);
        note.Text=summary;
    }

    readonly HashSet<long> bids=new();
    CancellationTokenSource? lookingUpBids;
    readonly ComboBox? contractType;
    readonly TextBlock bidderNote=new(){TextWrapping=TextWrapping.Wrap,Margin=new(4,1,4,3),Visibility=Visibility.Collapsed};

    // The bid endpoint identifies characters only. Never infer corporation ownership from their membership.
    async void FindBids()
    {
        lookingUpBids?.Cancel();
        bidderNote.Visibility=Visibility.Collapsed;
        bids.Clear();
        Filter();
        if(contractStatus?.SelectedItem as string!="出价者" || grid.ItemsSource is not ContractRow[] rows)return;
        using var stop=new CancellationTokenSource();
        lookingUpBids=stop;
        var ct=stop.Token;
        var auctions=rows.Where(row=>row.Entry.type=="auction").ToArray();
        var org=bound.Corp;
        bidderNote.Visibility=Visibility.Visible;
        var scope=org.HasValue?"仅核对当前读取角色，不代表军团全部出价":"仅核对合同列表中关联的已授权角色";
        bidderNote.Text=$"{scope} · 正在核对 {auctions.Length:N0} 份拍卖…";
        try
        {
            var matched=new System.Collections.Concurrent.ConcurrentBag<long>();
            var tokens=new System.Collections.Concurrent.ConcurrentDictionary<long,Lazy<Task<string>>>();
            int failed=0;
            await Parallel.ForEachAsync(auctions,new ParallelOptions{MaxDegreeOfParallelism=2,CancellationToken=ct},async (row,c)=>
            {
                try
                {
                    var id=row.Readers[0];
                    var token=await tokens.GetOrAdd(id,key=>new(()=>Token(services,key,source,ct))).Value;
                    var entries=await api.Bids(id,org,row.合同ID,token,c);
                    if(entries.Any(b=>row.Readers.Contains(b.bidder_id)))matched.Add(row.合同ID);
                }
                catch(EsiHttpException e)when((int)e.StatusCode is 401 or 403 or 420 or 429){throw;}
                catch(Exception)when(!c.IsCancellationRequested){Interlocked.Increment(ref failed);}
            });
            ct.ThrowIfCancellationRequested();
            bids.UnionWith(matched);
            Filter();
            bidderNote.Text=$"{scope} · 已核对 {auctions.Length-failed}/{auctions.Length} 份拍卖"+(failed>0?"，未返回的出价未知":"");
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){}
        catch(Exception){if(!ct.IsCancellationRequested)bidderNote.Text="出价未能核对，结果未知。请检查授权或稍后重试。";}
        finally{if(lookingUpBids==stop)lookingUpBids=null;}
    }
}
