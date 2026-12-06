#!/usr/bin/env python3
"""Public demo SchLib bundle (examples/demo-usb-ldo) (Altium conventions: 100 mil grid, boxed bodies #FFFFB0/#800000 smallest,
passive glyphs #0000FF small, black pins, 200 mil pins on boxed parts, GND bottom, supply top)."""
import json
import sys
B="#0000FF"
def m(v): return f"{v}mil"
def pt(x,y): return [m(x),m(y)]
# (x, y) is the pin's free (electrical) end; `ori` names the direction from that end toward the body.
# Altium stores a pin by its body-side Location and an outward orientation: free end = Location + length
# along the orientation (docs/SHEET-DRAWING-PLAN-SPEC.md, "Pin hotspots").
_INWARD={"0 Degrees":(1,0,"180 Degrees"),"180 Degrees":(-1,0,"0 Degrees"),"90 Degrees":(0,1,"270 Degrees"),"270 Degrees":(0,-1,"90 Degrees")}
def pin(des,name,x,y,ori,el="Passive",length=200,show_name=True,show_des=True):
    dx,dy,out=_INWARD[ori]
    return {"kind":"pin","designator":str(des),"name":name,"at":pt(x+dx*length,y+dy*length),"length":m(length),"orientation":out,"electrical":el,"show_name":show_name,"show_designator":show_des}
def box(x1,y1,x2,y2): return {"kind":"rectangle","at":pt(x1,y1),"corner":pt(x2,y2),"color":"#800000","area_color":"#FFFFB0","solid":True,"line_width":"smallest"}
def line(a,b,w="small"): return {"kind":"line","at":pt(*a),"corner":pt(*b),"color":B,"line_width":w}
def poly(points,w="small"): return {"kind":"polyline","vertices":[pt(*p) for p in points],"color":B,"line_width":w}
def sym(name,desc,prefix,prims,dx=0,dy=0):
    return {"address":"schlib.symbol."+name.lower(),"kind":"symbol","name":name,"spec":{"description":desc,"implementations":[],
      "primitives":[{"kind":"designator","part":-1,"value":prefix+"?"},{"kind":"parameter","name":"Comment","part":-1,"value":"*"}]+prims}}
L,R,UP,DN="0 Degrees","180 Degrees","90 Degrees","270 Degrees"
syms=[
 sym("RES","Chip resistor","R",[poly([(-100,-40),(100,-40),(100,40),(-100,40),(-100,-40)]),
     pin(1,"1",-200,0,L,length=100,show_name=False,show_des=False),pin(2,"2",200,0,R,length=100,show_name=False,show_des=False)]),
 sym("CAP","Ceramic capacitor","C",[line((-30,-100),(-30,100),"small"),line((30,-100),(30,100),"small"),
     pin(1,"1",-200,0,L,length=170,show_name=False,show_des=False),pin(2,"2",200,0,R,length=170,show_name=False,show_des=False)]),
 sym("LED","Light-emitting diode","D",[poly([(-50,-50),(-50,50),(50,0),(-50,-50)]),line((50,-50),(50,50)),
     poly([(0,60),(50,110)]),poly([(30,110),(50,110),(50,90)]),poly([(40,40),(90,90)]),poly([(70,90),(90,90),(90,70)]),
     pin(1,"A",-200,0,L,length=150,show_name=False,show_des=False),pin(2,"K",200,0,R,length=150,show_name=False,show_des=False)]),
 sym("LDO_3V3_SOT23-5","3.3 V 600 mA LDO regulator, SOT-23-5 (AP2112K-3.3 pinout)","U",[box(-300,-200,300,200),
     pin(1,"VIN",-500,100,L,"Power"),pin(3,"EN",-500,-100,L,"Input"),pin(5,"VOUT",500,100,R,"Power"),
     pin(4,"NC",500,-100,R,"Passive"),pin(2,"GND",0,-400,UP,"Power")]),
 sym("USB_C_POWER","USB Type-C receptacle, power only (VBUS, CC1, CC2, GND, shield)","J",[box(-300,-300,300,300),
     pin(1,"VBUS",500,200,R,"Power"),pin(2,"CC1",500,100,R,"Passive"),pin(3,"CC2",500,0,R,"Passive"),
     pin(4,"GND",500,-100,R,"Power"),pin(5,"SHIELD",500,-200,R,"Passive")]),
 sym("HDR_1X2","Pin header 1x2, 2.54 mm","J",[box(0,-200,200,200),pin(1,"1",-200,100,L,length=200,show_name=False),pin(2,"2",-200,-100,L,length=200,show_name=False)]),
 sym("HDR_1X6","Pin header 1x6, 2.54 mm","J",[box(-200,-400,0,300),*[pin(i+1,str(i+1),200,200-100*i,R,length=200,show_name=False) for i in range(6)]]),
 sym("TEMP_SENSOR_I2C","Digital temperature sensor, I2C, SOIC-8 (LM75 pinout)","U",[box(-400,-400,400,300),
     pin(1,"SDA",-600,200,L,"I/O"),pin(2,"SCL",-600,100,L,"Input"),pin(7,"A0",-600,-100,L,"Input"),pin(6,"A1",-600,-200,L,"Input"),
     pin(5,"A2",-600,-300,L,"Input"),pin(3,"OS",600,200,R,"Open Collector"),pin(8,"VDD",0,500,DN,"Power"),pin(4,"GND",0,-600,UP,"Power")]),
 sym("TP","Test point","TP",[poly([(0,0),(50,50),(0,100),(-50,50),(0,0)]),pin(1,"1",0,-100,UP,length=100,show_name=False,show_des=False)]),
]
out = sys.argv[1] if len(sys.argv) > 1 else "examples/demo-usb-ldo/EtchDemo.desired.json"
json.dump({"schema":"org.etch.library-bundle","version":"1.0.0","library_kind":"SchLib","library_name":"EtchDemo","resources":syms},open(out,'w',encoding='utf-8'),indent=1,sort_keys=True)

