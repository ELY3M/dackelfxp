FROM alpine:3.22
# Dropbear plus BusyBox tools and no sftp-server, like the firmware of many cameras and routers (user dackel/dackel).
RUN apk add --no-cache dropbear && test ! -e /usr/lib/ssh/sftp-server && test ! -e /usr/libexec/sftp-server \
 && adduser -D -s /bin/sh dackel && echo 'dackel:dackel' | chpasswd && mkdir -p /etc/dropbear
EXPOSE 22
CMD ["dropbear", "-F", "-E", "-R"]
