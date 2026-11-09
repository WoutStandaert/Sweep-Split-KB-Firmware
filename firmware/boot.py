# Runs once at power-up, before code.py. Changes here only take effect after
# a hard reset (unplug and replug, or press the reset button).
#
# Adds a second USB serial port ("data") next to the normal console. code.py
# writes the active layer to it, and overlay/layer_overlay.py reads it to show
# the layer on screen.
import usb_cdc

usb_cdc.enable(console=True, data=True)
