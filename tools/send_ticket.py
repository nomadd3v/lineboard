#!/usr/bin/env python3
"""Send one synthetic ESC/POS kitchen ticket to a LineBoard printer listener (default 127.0.0.1:9100).

    python3 tools/send_ticket.py [host] [port]

The ticket is made up; nothing here talks to a real POS.
"""
import socket
import sys

host = sys.argv[1] if len(sys.argv) > 1 else "127.0.0.1"
port = int(sys.argv[2]) if len(sys.argv) > 2 else 9100

ticket = (
    "  Order: 1042             Server: Sam U.\r\n"
    "                  Dine In                 \r\n"
    "  ----------------------------------------\r\n"
    "  Table: A2                               \r\n"
    "  ----------------------------------------\r\n"
    "  2  TACOS                                \r\n"
    "       Carnitas                           \r\n"
    "       No Onions                          \r\n"
    "  ----------------------------------------\r\n"
    "  1  CAESAR SALAD                         \r\n"
    "       Dressing on the side               \r\n"
    "  ----------------------------------------\r\n"
    "       Sent: 01/01/2026 - 12:00:00 PM     \r\n"
    "                 Ticket: 1042             \r\n"
)

with socket.create_connection((host, port), timeout=5) as s:
    s.sendall(ticket.encode("latin-1"))
print(f"sent 1 ticket to {host}:{port}")
