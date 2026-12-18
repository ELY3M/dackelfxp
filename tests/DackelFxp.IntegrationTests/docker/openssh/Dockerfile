FROM ubuntu:24.04
# OpenSSH with password login for the SFTP integration tests (user dackel/dackel, test folder ~/upload).
RUN apt-get update && apt-get install -y --no-install-recommends openssh-server && rm -rf /var/lib/apt/lists/* \
 && useradd -m -s /bin/bash dackel && echo 'dackel:dackel' | chpasswd \
 && mkdir -p /home/dackel/upload /run/sshd && chown dackel:dackel /home/dackel/upload \
 && printf 'PasswordAuthentication yes\nKbdInteractiveAuthentication yes\n' > /etc/ssh/sshd_config.d/dackelfxp.conf
EXPOSE 22
CMD ["/usr/sbin/sshd", "-D", "-e"]
