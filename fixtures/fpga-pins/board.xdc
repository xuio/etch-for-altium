## Example board pin constraints
set_property PACKAGE_PIN A1 [get_ports clk]
set_property IOSTANDARD LVCMOS33 [get_ports clk]
set_property -dict { PACKAGE_PIN A2 IOSTANDARD LVCMOS33 } [get_ports {led[0]}]
set_property -dict { PACKAGE_PIN B1   IOSTANDARD LVCMOS33 } \
    [get_ports {led[1]}]
set_property PACKAGE_PIN B2 [get_ports uart_tx]; # trailing comment
set_property PACKAGE_PIN C1 [get_ports "uart_rx"]
