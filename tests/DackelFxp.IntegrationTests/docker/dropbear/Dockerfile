FROM ubuntu:24.04
# Dropbear without an sftp-server binary (user dackel/dackel): the login works, starting SFTP does not.
RUN apt-get update && apt-get install -y --no-install-recommends dropbear-bin && rm -rf /var/lib/apt/lists/* \
 && useradd -m -s /bin/bash dackel && echo 'dackel:dackel' | chpasswd \
 && mkdir -p /etc/dropbear && test ! -e /usr/lib/sftp-server
EXPOSE 22
CMD ["dropbear", "-F", "-E", "-R"]
