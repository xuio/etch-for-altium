using Etch.ProviderData;

const int width=100;
const int height=100;
var baseline=new int[width*height];
for(var y=25;y<75;y++)for(var x=25;x<75;x++)baseline[y*width+x]=0x00FF00FF;
var same=(int[])baseline.Clone();
Require(NativeRenderPixelComparison.Compare(baseline,same,width,height).Reason=="EXACT_PIXELS","exact");

var edge=(int[])baseline.Clone();
edge[25*width+25]=0x00D500D5;
edge[25*width+74]=0x00E200E2;
var accepted=NativeRenderPixelComparison.Compare(baseline,edge,width,height);
Require(accepted.Equivalent&&accepted.ChangedPixels==2&&accepted.Reason=="BOUNDED_NATIVE_ANTIALIAS","edge AA");
var highDelta=(int[])baseline.Clone();
highDelta[25*width+25]=0x00010001;
Require(NativeRenderPixelComparison.Compare(baseline,highDelta,width,height).Equivalent,"edge AA with high intensity delta and shared core");
var blended=(int[])baseline.Clone();
blended[25*width+25]=0x00423E42;
var blendedFresh=(int[])blended.Clone();
blendedFresh[25*width+25]=0x00483848;
Require(NativeRenderPixelComparison.Compare(blended,blendedFresh,width,height).Equivalent,"blended layer edge");
var supportBlend=(int[])baseline.Clone();
supportBlend[25*width+25]=0x007B057B;
Require(NativeRenderPixelComparison.Compare(baseline,supportBlend,width,height).Equivalent,"antialias channel-support blend");
var darkEdge=(int[])baseline.Clone();
darkEdge[24*width+25]=0x00002600;
var darkEdgeFaded=(int[])darkEdge.Clone();
darkEdgeFaded[24*width+25]=0;
Require(NativeRenderPixelComparison.Compare(darkEdge,darkEdgeFaded,width,height).Equivalent,"dark antialias sample fades to background");
var faintLine=new int[width*height];
for(var x=10;x<90;x++)faintLine[5*width+x]=0x00004900;
var faintShifted=(int[])faintLine.Clone();
faintShifted[5*width+10]=0;
faintShifted[5*width+90]=0x00004900;
Require(NativeRenderPixelComparison.Compare(faintLine,faintShifted,width,height).Equivalent,"faint stroke antialias shift");

var missingPad=(int[])baseline.Clone();
for(var y=40;y<50;y++)for(var x=40;x<50;x++)missingPad[y*width+x]=0;
Require(!NativeRenderPixelComparison.Compare(baseline,missingPad,width,height).Equivalent,"missing interior pad");

var recolored=(int[])baseline.Clone();
recolored[25*width+25]=0x0000FF00;
Require(!NativeRenderPixelComparison.Compare(baseline,recolored,width,height).Equivalent,"changed layer color");

var isolated=new int[width*height];
isolated[10*width+10]=0x00FF00FF;
var dimmed=(int[])isolated.Clone();
dimmed[10*width+10]=0x00010001;
Require(!NativeRenderPixelComparison.Compare(isolated,dimmed,width,height).Equivalent,"isolated feature lost brightness");

var widespread=(int[])baseline.Clone();
for(var x=25;x<75;x++)for(var y=25;y<28;y++)widespread[y*width+x]=0x00D500D5;
Require(!NativeRenderPixelComparison.Compare(baseline,widespread,width,height).Equivalent,"widespread edge change");
Require(!NativeRenderPixelComparison.Compare(baseline,same,width+1,height).Equivalent,"dimensions");
Console.WriteLine("native render decoded-pixel comparison: 12 assertions passed");

static void Require(bool condition,string name)
{
    if(!condition)throw new InvalidOperationException($"Native render pixel comparison failed: {name}");
}
