#!/usr/bin/env bash
set -euo pipefail

# Configure USB-A-to-C CDC-NCM Ethernet gadget (169.254.77.2/16) for Golem Play <-> Windows UsbNcm.
G_DIR="/sys/kernel/config/usb_gadget/golem_play"
GADGET_IP="169.254.77.2"

find_udc() {
  if [ -d /sys/class/udc ]; then
    ls /sys/class/udc 2>/dev/null | head -n 1 || true
  fi
}

teardown_gadget() {
  if [ -d "$G_DIR" ]; then
    if [ -w "$G_DIR/UDC" ]; then echo "" > "$G_DIR/UDC" 2>/dev/null || true; fi
    rm -f "$G_DIR/configs/c.1/ncm.usb0" "$G_DIR/os_desc/c.1" 2>/dev/null || true
    rmdir "$G_DIR/configs/c.1/strings/0x409" "$G_DIR/configs/c.1" "$G_DIR/functions/ncm.usb0" "$G_DIR/strings/0x409" "$G_DIR" 2>/dev/null || true
  fi
}

echo "=== Golem Play USB-C Direct-Link Setup ==="

sudo modprobe libcomposite 2>/dev/null || modprobe libcomposite 2>/dev/null || true
sudo modprobe usb_f_ncm 2>/dev/null || modprobe usb_f_ncm 2>/dev/null || true
sudo mount -t configfs none /sys/kernel/config 2>/dev/null || true

UDC_NAME="$(find_udc)"
if [ -z "$UDC_NAME" ] && [ -d /sys/class/usb_role ]; then
  for role_file in /sys/class/usb_role/*/role; do
    [ -e "$role_file" ] || continue
    echo device | sudo tee "$role_file" >/dev/null 2>&1 || true
  done
  for _ in 1 2 3 4 5 6; do
    UDC_NAME="$(find_udc)"
    [ -n "$UDC_NAME" ] && break
    sleep 0.25
  done
fi

if [ -z "$UDC_NAME" ]; then
  echo "NO_UDC: No USB Device Controller (/sys/class/udc) exposed on this handheld." >&2
  echo "Try the other USB-C port, or enable USB Dual-Role Device (DRD) in BIOS." >&2
  exit 10
fi

sudo bash -c "
  set -euo pipefail
  G_DIR='$G_DIR'
  if [ -d \"\$G_DIR\" ]; then
    if [ -w \"\$G_DIR/UDC\" ]; then echo '' > \"\$G_DIR/UDC\" 2>/dev/null || true; fi
    rm -f \"\$G_DIR/configs/c.1/ncm.usb0\" \"\$G_DIR/os_desc/c.1\" 2>/dev/null || true
    rmdir \"\$G_DIR/configs/c.1/strings/0x409\" \"\$G_DIR/configs/c.1\" \"\$G_DIR/functions/ncm.usb0\" \"\$G_DIR/strings/0x409\" \"\$G_DIR\" 2>/dev/null || true
  fi
  mkdir -p \"\$G_DIR/strings/0x409\" \"\$G_DIR/configs/c.1/strings/0x409\" \"\$G_DIR/functions/ncm.usb0\"
  echo 0x1d6b > \"\$G_DIR/idVendor\"
  echo 0x0104 > \"\$G_DIR/idProduct\"
  echo 0x0100 > \"\$G_DIR/bcdDevice\"
  echo 0x0200 > \"\$G_DIR/bcdUSB\"
  echo 0xEF > \"\$G_DIR/bDeviceClass\" 2>/dev/null || true
  echo 0x02 > \"\$G_DIR/bDeviceSubClass\" 2>/dev/null || true
  echo 0x01 > \"\$G_DIR/bDeviceProtocol\" 2>/dev/null || true
  echo 'golem-handheld' > \"\$G_DIR/strings/0x409/serialnumber\"
  echo 'Golem' > \"\$G_DIR/strings/0x409/manufacturer\"
  echo 'Golem Play USB Link' > \"\$G_DIR/strings/0x409/product\"
  echo 'CDC NCM' > \"\$G_DIR/configs/c.1/strings/0x409/configuration\"
  echo 250 > \"\$G_DIR/configs/c.1/MaxPower\" 2>/dev/null || true
  echo '02:67:6f:6c:65:01' > \"\$G_DIR/functions/ncm.usb0/dev_addr\" 2>/dev/null || true
  echo '02:67:6f:6c:65:02' > \"\$G_DIR/functions/ncm.usb0/host_addr\" 2>/dev/null || true
  if [ -d \"\$G_DIR/os_desc\" ]; then
    echo 1 > \"\$G_DIR/os_desc/use\" 2>/dev/null || true
    echo 0xcd > \"\$G_DIR/os_desc/b_vendor_code\" 2>/dev/null || true
    echo 'MSFT100' > \"\$G_DIR/os_desc/qw_sign\" 2>/dev/null || true
    mkdir -p \"\$G_DIR/functions/ncm.usb0/os_desc/interface.ncm\" 2>/dev/null || true
    echo 'WINNCM' > \"\$G_DIR/functions/ncm.usb0/os_desc/interface.ncm/compatible_id\" 2>/dev/null || true
    ln -s \"\$G_DIR/configs/c.1\" \"\$G_DIR/os_desc/c.1\" 2>/dev/null || true
  fi
  ln -s \"\$G_DIR/functions/ncm.usb0\" \"\$G_DIR/configs/c.1/ncm.usb0\"
  echo '$UDC_NAME' > \"\$G_DIR/UDC\"
  IFNAME='usb0'
  if [ -r \"\$G_DIR/functions/ncm.usb0/ifname\" ]; then
    READ_IF=\"\$(tr -d '\\r\\n' < \"\$G_DIR/functions/ncm.usb0/ifname\" 2>/dev/null || true)\"
    [ -n \"\$READ_IF\" ] && IFNAME=\"\$READ_IF\"
  fi
  for _ in 1 2 3 4 5 6 7 8; do
    ip link show \"\$IFNAME\" >/dev/null 2>&1 && break
    sleep 0.25
  done
  if command -v nmcli >/dev/null 2>&1; then
    nmcli dev set \"\$IFNAME\" managed no 2>/dev/null || true
  fi
  ip link set \"\$IFNAME\" up
  ip addr replace '$GADGET_IP/16' dev \"\$IFNAME\"
  echo \"OK: UDC=$UDC_NAME IFACE=\$IFNAME IP=$GADGET_IP\"
"
