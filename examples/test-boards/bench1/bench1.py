"""BENCH1 as a typed design source (IR-1): USB-C, ESD, I2C sensor (TOP), 5 V to 3.3 V LDO (POWER), STM32 (MCU).

Compile offline: ``compile_file("examples/test-boards/bench1/bench1.py")``. Connectivity only; the drawn book,
placement and copper stay where they are (BENCH1 is not migrated).
"""
from etch_for_altium.design import (Board, Copper, Dielectric, DiffPair, Interface, Module, Net, Outline, Rule,
                                    Stackup)
from bench1_parts import (Ap2112k33, Button, Cap, Crystal4, I2cHeader, Led, Lm75, Res, Stm32f103cbu6, SwdHeader,
                          UsbC2, Usblc6)


class I2C(Interface):
    signals = ("SDA", "SCL")


class Ldo3V3(Module):
    """5 V to 3.3 V LDO with input and output capacitors."""
    sheet = "POWER"

    def build(self, vin, vout, gnd):
        u = self.add("u", Ap2112k33(comment="AP2112K-3.3", ref="U2"))
        vin += (u.VIN, u.EN)
        vout += u.VOUT
        gnd += u.GND
        u.NC.nc()
        self.add("c_in", Cap("1uF", ref="C2")).connect(gnd, vin)
        for i, (value, ref) in enumerate((("10uF", "C3"), ("100nF", "C4"))):
            self.add(f"c_out[{i}]", Cap(value, ref=ref)).connect(gnd, vout)


class Mcu(Module):
    """STM32F103 with decoupling, reset, boot, crystal, USB pull-up, SWD header and two LEDs."""
    sheet = "MCU"

    UNUSED = ("2", "3", "4", "10", "11", "12", "13", "14", "15", "16", "17", "20", "21", "22", "25", "26", "27",
              "28", "29", "30", "31", "38", "39", "40", "41", "45", "46")

    def build(self, v33, gnd, i2c, usb_dp, usb_dn):
        u = self.add("u", Stm32f103cbu6(comment="STM32F103CBU6", ref="U1"))
        for n in ("1", "24", "36", "48", "9"):
            v33 += u.pin(n)
        for n in ("8", "23", "35", "47", "49"):
            gnd += u.pin(n)
        for n in self.UNUSED:
            u.pin(n).nc()
        decoupling = (("100nF", "C5"), ("100nF", "C6"), ("100nF", "C7"), ("100nF", "C8"), ("100nF", "C9"),
                      ("4.7uF", "C10"), ("10uF", "C11"))
        for i, (value, ref) in enumerate(decoupling):
            self.add(f"c_dec[{i}]", Cap(value, ref=ref)).connect(gnd, v33)

        nrst = Net("NRST")
        nrst += u.NRST
        self.add("c_rst", Cap("100nF", ref="C12")).connect(gnd, nrst)
        self.add("r_rst", Res("10k", ref="R6")).connect(nrst, v33)
        self.add("sw_rst", Button(comment="TS-1187A", ref="S1")).connect(gnd, nrst)

        boot0 = Net("BOOT0")
        boot0 += u.BOOT0
        self.add("r_boot", Res("10k", ref="R7")).connect(gnd, boot0)

        osc_in, osc_out = Net("OSC_IN"), Net("OSC_OUT")
        osc_in += u["PD0-OSC_IN"]
        osc_out += u["PD1-OSC_OUT"]
        y = self.add("xtal", Crystal4("8MHz", comment="8 MHz 20pF", ref="Y1"))
        osc_in += y.X1
        osc_out += y.X2
        gnd += y.pins_named("CASE")
        self.add("c_osc[0]", Cap("20pF", ref="C13")).connect(gnd, osc_in)
        self.add("c_osc[1]", Cap("20pF", ref="C14")).connect(gnd, osc_out)

        usb_dn += u.PA11
        usb_dp += u.PA12
        self.add("r_dp", Res("1.5k", ref="R5")).connect(usb_dp, v33)
        i2c.SCL += u.PB6
        i2c.SDA += u.PB7

        swdio, swclk, swdio_x, swclk_x = Net("SWDIO"), Net("SWCLK"), Net("SWDIO_X"), Net("SWCLK_X")
        swdio += u.PA13
        swclk += u.PA14
        self.add("r_swdio", Res("22R", ref="R8")).connect(swdio, swdio_x)
        self.add("r_swclk", Res("22R", ref="R9")).connect(swclk, swclk_x)
        swd = self.add("swd", SwdHeader(comment="SWD header 1x5", ref="X2"))
        swd.connect(v33, swdio_x, swclk_x, nrst, gnd)

        for i, (gpio, color, led_ref, r_ref) in enumerate((("PB0", "Green", "LED1", "R10"),
                                                           ("PB1", "Red", "LED2", "R11"))):
            drive = Net("LED_G" if i == 0 else "LED_R")
            drive += u[gpio]
            led = self.add(f"led[{i}]", Led(comment=color, ref=led_ref))
            r = self.add(f"r_led[{i}]", Res("1k", ref=r_ref))
            cathode = Net()  # unnamed: Altium names it Net<des>_<pin>
            led.connect(v33, cathode)
            r.connect(drive, cathode)


class Bench1(Board):
    """USB-C, ESD, I2C sensor on the top sheet; power and MCU as child sheets."""
    name = "Bench1"
    # IR-3 header (H169: unit first). Values = the applied BENCH1 header (applied-header.json); the
    # remaining applied rules are Altium defaults or schematic-generated and are not declared here.
    unit = "mm"
    outline = Outline.rect("40mm", "30mm")
    holes: list = []
    # loss_tangent and type: applied-header.json does not hold them; "0" and "none" (eNoDielectric) are what Altium
    # reads back on this 4-layer stack (pcb.board_setup.inspect, STACKUP-EMIT1); the loss tangent is not writable.
    stackup = Stackup(
        Copper("Top Layer", "35um"), Dielectric("0.2mm", er="4.4", loss_tangent="0", type="none"),
        Copper("GND1", "15.2um", plane_net="GND"), Dielectric("1.065mm", er="4.6", loss_tangent="0", type="none"),
        Copper("GND2", "15.2um", plane_net="GND"), Dielectric("0.2mm", er="4.4", loss_tangent="0", type="none"),
        Copper("Bottom Layer", "35um"),  # the applied 12.6mil er 4.8 below it is Altium's V7 placeholder (IR-3B)
    )
    rules = [
        Rule("Clearance", "clearance", gap="0.15mm"),
        Rule("Width", "width", priority=4, min="0.2mm", preferred="0.2mm", max="1mm"),
        Rule("WidthPower", "width", priority=3, scope1="InNet('VBUS') Or InNet('+3V3') Or InNet('GND')",
             min="0.4mm", preferred="0.4mm", max="1mm"),
        Rule("Width_U1_GND", "width", priority=2,
             scope1="InNet('GND') And InRegion(25.4mm, 10.4mm, 33.6mm, 18.6mm)",
             min="0.2mm", preferred="0.25mm", max="0.4mm"),
        Rule("PlaneConnect_U1_EP", "plane-connect", scope1="IsVia And InNet('GND') And InRegion(26.7mm, 11.7mm, "
             "32.3mm, 17.3mm)", connect_style="direct", expansion="20mil", air_gap="10mil", relief_width="10mil"),
        Rule("PlaneClearance", "plane-clearance", gap="0.2mm"),
        Rule("RoutingVias", "routing-via-style", min_diameter="0.6mm", preferred_diameter="0.6mm",
             max_diameter="0.6mm", min_hole="0.3mm", preferred_hole="0.3mm", max_hole="0.3mm"),
        Rule("DiffPairsUSB_D", "differential-pairs-routing", scope1="InDifferentialPair('USB_D')",
             min_width="0.2mm", preferred_width="0.2mm", max_width="0.2mm", min_gap="0.15mm",
             preferred_gap="0.15mm", max_gap="0.15mm", max_uncoupled="250mil"),
    ]
    net_classes: list = []
    diff_pairs = [DiffPair("USB_D", "USB_D_P", "USB_D_N")]

    def build(self):
        vbus, v33, gnd = Net("VBUS"), Net("+3V3"), Net("GND")
        cc1, cc2 = Net("CC1"), Net("CC2")
        usb_dp, usb_dn = Net("USB_D_P"), Net("USB_D_N")
        i2c = I2C("I2C")

        usb = self.add("usb", UsbC2(comment="TYPE-C-31-M-12", ref="X1"))
        usb.connect(vbus, cc1, cc2, gnd, gnd, usb_dp, usb_dn)
        self.add("r_cc[0]", Res("5.1k", ref="R1")).connect(gnd, cc1)
        self.add("r_cc[1]", Res("5.1k", ref="R2")).connect(gnd, cc2)

        esd_usb = self.add("esd_usb", Usblc6(comment="USBLC6-2SC6", ref="U3"))
        usb_dp += esd_usb.pins_named("IO1")
        usb_dn += esd_usb.pins_named("IO2")
        vbus += esd_usb.VBUS
        gnd += esd_usb.GND

        esd_i2c = self.add("esd_i2c", Usblc6(comment="USBLC6-2SC6", ref="U4"))
        i2c.SDA += esd_i2c.pins_named("IO1")
        i2c.SCL += esd_i2c.pins_named("IO2")
        v33 += esd_i2c.VBUS
        gnd += esd_i2c.GND

        self.add("r_sda", Res("4.7k", ref="R3")).connect(i2c.SDA, v33)
        self.add("r_scl", Res("4.7k", ref="R4")).connect(i2c.SCL, v33)
        self.add("c_sense", Cap("100nF", ref="C1")).connect(gnd, v33)

        sensor = self.add("sensor", Lm75(comment="LM75BD", ref="U5"))
        i2c.SDA += sensor.SDA
        i2c.SCL += sensor.SCL
        sensor.OS.nc()
        gnd += (sensor.GND, sensor.A0, sensor.A1, sensor.A2)
        v33 += sensor.VDD

        hdr = self.add("i2c_hdr", I2cHeader(comment="I2C header 1x4", ref="X3"))
        hdr.connect(v33, i2c.SDA, i2c.SCL, gnd)

        self.add("power", Ldo3V3(vbus, v33, gnd))
        self.add("mcu", Mcu(v33, gnd, i2c, usb_dp, usb_dn))
