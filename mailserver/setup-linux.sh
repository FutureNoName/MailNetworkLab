#!/usr/bin/env bash
# MailNetworkLab mail servers: Postfix + Dovecot on loopback, two synthetic providers.
#   ru.lab  provider of side A      fr.lab  provider of side B
# Intended for a disposable Linux VM or a dedicated WSL2 distribution: it replaces /etc/postfix/main.cf and master.cf.
# Usage: sudo ./setup-linux.sh            (install/refresh and start)
#        sudo ./setup-linux.sh stop
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
password="${MNL_PASSWORD:-lab-password-1}"

if [[ "${1:-}" == "stop" ]]; then
  postfix stop 2>/dev/null || true
  doveadm -c /etc/mnl/dovecot.conf stop 2>/dev/null || true
  exit 0
fi

command -v postconf >/dev/null && command -v dovecot >/dev/null || {
  echo "Install first: apt-get install postfix dovecot-imapd dovecot-lmtpd" >&2; exit 1; }

id mnlmail >/dev/null 2>&1 || useradd --system --home-dir /var/lib/mnl-mail --shell /usr/sbin/nologin mnlmail
install -d -o mnlmail -g mnlmail /var/lib/mnl-mail
install -d /etc/mnl /var/log/mnl /var/lib/dovecot-mnl

if [[ ! -f /etc/mnl/lab.crt ]]; then
  openssl req -x509 -newkey rsa:2048 -nodes -days 365 -subj "/CN=mail.lab" \
    -addext "subjectAltName=DNS:mail.lab,IP:127.0.0.1" \
    -keyout /etc/mnl/lab.key -out /etc/mnl/lab.crt 2>/dev/null
  chmod 600 /etc/mnl/lab.key
fi

# Synthetic test users only. Add more lines in the same format if needed.
cat > /etc/mnl/users <<USERS
alice@ru.lab:{PLAIN}${password}::::::
bob@fr.lab:{PLAIN}${password}::::::
USERS
chmod 640 /etc/mnl/users; chgrp dovecot /etc/mnl/users 2>/dev/null || true
cp "$here/dovecot.conf" /etc/mnl/dovecot.conf

[[ -f /etc/postfix/main.cf.before-mnl || ! -f /etc/postfix/main.cf ]] || cp /etc/postfix/main.cf /etc/postfix/main.cf.before-mnl
[[ -f /etc/postfix/master.cf.before-mnl ]] || cp /etc/postfix/master.cf /etc/postfix/master.cf.before-mnl
cp "$here/postfix-main.cf" /etc/postfix/main.cf
cp /etc/postfix/master.cf.before-mnl /etc/postfix/master.cf
cat "$here/postfix-master.cf" >> /etc/postfix/master.cf
# The stock port-25 listener is not used; providers talk to each other only through the lab links.
sed -i 's/^smtp      inet  n       -       y       -       -       smtpd$/#&  (disabled by MailNetworkLab)/' /etc/postfix/master.cf
cp "$here/postfix-transport" /etc/postfix/transport
postmap /etc/postfix/transport

# The distribution's own Dovecot would hold port 993.
systemctl stop dovecot 2>/dev/null || service dovecot stop 2>/dev/null || doveadm stop 2>/dev/null || true

postfix check
if postfix status >/dev/null 2>&1; then postfix reload; else postfix start; fi >/dev/null 2>&1 </dev/null   # creates /var/spool/postfix/private
dovecot -c /etc/mnl/dovecot.conf -n >/dev/null      # validate before starting
doveadm -c /etc/mnl/dovecot.conf stop 2>/dev/null || true
dovecot -c /etc/mnl/dovecot.conf </dev/null >/dev/null 2>&1
echo "READY mail servers: IMAPS 127.0.0.1:993, submission 127.0.0.1:465, provider inbound 127.0.0.1:2525"
echo "Users: alice@ru.lab, bob@fr.lab (password from MNL_PASSWORD or the default)"
