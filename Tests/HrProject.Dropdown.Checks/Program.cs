using System.Text.Json;
using HrProject.Client.Components;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

var js=new SelectRuntime();
using var services=new ServiceCollection().AddLogging().AddSingleton<IJSRuntime>(js).BuildServiceProvider();
await using var renderer=new SelectRenderer(services,services.GetRequiredService<ILoggerFactory>());
var passed=0;
void Check(bool condition,string name){if(!condition)throw new Exception("FAILED: "+name);passed++;Console.WriteLine("PASS: "+name);}
await renderer.Dispatcher.InvokeAsync(async()=>
{
    var id=renderer.Mount();
    async Task Render()
    {
        RenderFragment native=builder=>
        {
            builder.OpenElement(0,"select");
            foreach(var option in js.Options)
            {builder.OpenElement(1,"option");builder.AddAttribute(2,"value",option.Value);builder.AddContent(3,option.Text);builder.CloseElement();}
            builder.CloseElement();
        };
        await renderer.Render(id,ParameterView.FromDictionary(new Dictionary<string,object?>{{"ChildContent",native}}));
        await Task.Yield();
    }
    async Task Event(string name,EventArgs args,int index=0)
    {
        var frames=renderer.Frames(id);
        var handlers=frames.Where(f=>f.FrameType==RenderTreeFrameType.Attribute&&f.AttributeName==name).ToList();
        await renderer.DispatchEventAsync(handlers[index].AttributeEventHandlerId,null,args);
        await Task.Yield();
    }
    int Buttons()=>renderer.Frames(id).Count(f=>f.FrameType==RenderTreeFrameType.Element&&f.ElementName=="button");
    string InputValue()
    {
        var frames=renderer.Frames(id);var input=Array.FindIndex(frames,f=>f.FrameType==RenderTreeFrameType.Element&&f.ElementName=="input");
        return frames.Skip(input+1).TakeWhile(f=>f.FrameType==RenderTreeFrameType.Attribute).First(f=>f.AttributeName=="value").AttributeValue?.ToString()??"";
    }
    await Render();
    Check(js.Reads<=4,"initial render settles without a render loop");
    await Event("onfocus",new FocusEventArgs());
    Check(Buttons()==1,"opening before lookup data arrives shows initial placeholder");
    js.Options.Add(new("ADVANCE","ลาล่วงหน้า"));js.Options.Add(new("RETROACTIVE","ลาย้อนหลัง"));
    await Render();
    Check(Buttons()==3,"async lookup options appear while dropdown is already open");
    var reads=js.Reads;await Render();
    Check(js.Reads-reads<=2,"identical option data does not cause repeated rendering");
    await Event("oninput",new ChangeEventArgs{Value="ย้อนหลัง"});
    Check(Buttons()==1,"search filters newly loaded options");
    await Render();Check(InputValue()=="ย้อนหลัง","parent renders preserve the user's search text");
    await Event("oninput",new ChangeEventArgs{Value=""});
    await Event("onclick",new MouseEventArgs(),1);
    Check(js.Selected=="ADVANCE"&&InputValue()=="ลาล่วงหน้า","first choice updates native selection and display");
    await Render();Check(InputValue()=="ลาล่วงหน้า","selected value remains after a parent render");
    js.Options=[new("","-- เลือกชนิดการลา --",true),new("SICK","ลาป่วย")];
    await Render();Check(InputValue()=="","cascading option changes clear a removed selection");
    await Event("onfocus",new FocusEventArgs());Check(Buttons()==2,"reopening shows current cascading options");
    js.Disabled=true;await Render();Check(Buttons()==0,"disabling a control closes its dropdown");
    js.Disabled=false;await Render();Check(Buttons()==0,"reenabling does not unexpectedly reopen the dropdown");
    Check(renderer.Errors.Count==0,"component rendered without exceptions");
});
Console.WriteLine($"{passed} dropdown component checks passed.");

sealed record Option(string Value,string Text,bool Selected=false,bool Disabled=false);
sealed class SelectRuntime : IJSRuntime
{
    public List<Option> Options {get;set;}=[new("","-- เลือกชนิดการลา --",true)];
    public bool Disabled{get;set;}
    public int Reads{get;private set;}
    public string? Selected{get;private set;}
    public ValueTask<TValue> InvokeAsync<TValue>(string identifier,object?[]? args)=>InvokeAsync<TValue>(identifier,CancellationToken.None,args);
    public ValueTask<TValue> InvokeAsync<TValue>(string identifier,CancellationToken cancellationToken,object?[]? args)
    {
        if(identifier=="hrSearchableSelect.read")
        {
            if(++Reads>100)throw new InvalidOperationException("Dropdown render loop detected");
            var selected=Options.FirstOrDefault(o=>o.Selected);
            var json=JsonSerializer.Serialize(new{Disabled,Placeholder=Options.FirstOrDefault(o=>o.Value=="")?.Text,
                SelectedText=selected?.Value.Length>0?selected.Text:"",Options});
            return ValueTask.FromResult(JsonSerializer.Deserialize<TValue>(json)!);
        }
        if(identifier=="hrSearchableSelect.select")
        {
            Selected=args?[1]?.ToString();Options=Options.Select(o=>o with{Selected=o.Value==Selected}).ToList();
            return ValueTask.FromResult(default(TValue)!);
        }
        throw new NotSupportedException(identifier);
    }
}
sealed class SelectRenderer(IServiceProvider services,ILoggerFactory loggerFactory) : Renderer(services,loggerFactory)
{
    public List<Exception> Errors {get;}=[];
    public override Dispatcher Dispatcher {get;}=Dispatcher.CreateDefault();
    public int Mount()=>AssignRootComponentId(InstantiateComponent(typeof(SearchableSelect)));
    public Task Render(int id,ParameterView parameters)=>RenderRootComponentAsync(id,parameters);
    public RenderTreeFrame[] Frames(int id){var range=GetCurrentRenderTreeFrames(id);return range.Array.Take(range.Count).ToArray();}
    protected override void HandleException(Exception exception)=>Errors.Add(exception);
    protected override Task UpdateDisplayAsync(in RenderBatch renderBatch)=>Task.CompletedTask;
}
