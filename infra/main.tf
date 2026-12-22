terraform {
  required_providers {
    aws = {
      source  = "hashicorp/aws"
      version = "~> 6.0"
    }
  }
}

provider "aws" {
  region = "us-east-2" # the project's region: the organization policy denies EC2 and Lightsail elsewhere

  default_tags {
    tags = {
      Project = "puck-luck"
    }
  }
}

variable "alert_email" {
  description = "Email address that gets the budget alert"
  type        = string
}

resource "aws_budgets_budget" "zero_spend" {
  name         = "puck-luck-zero-spend"
  budget_type  = "COST"
  limit_amount = "1"
  limit_unit   = "USD"
  time_unit    = "MONTHLY"

  notification {
    comparison_operator        = "GREATER_THAN"
    threshold                  = 100 # 100% of the $1 limit
    threshold_type             = "PERCENTAGE"
    notification_type          = "ACTUAL" # real spend, not a forecast
    subscriber_email_addresses = [var.alert_email]
  }
}

# The server. Lightsail picks the image by name, so no AMI lookup is needed.
resource "aws_lightsail_instance" "app" {
  name              = "puck-luck"
  availability_zone = "us-east-2a"
  blueprint_id      = "ubuntu_24_04"
  bundle_id         = "micro_3_0" # 1 GB RAM, $7/month

  # Runs once, as root, on the first boot: installs Docker and adds swap,
  # so 1 GB of memory is enough for Postgres, the API and the agent.
  # Lightsail puts its own lines in front and runs it all with /bin/sh, so no
  # shebang. replace() strips the \r that this file's Windows line endings add,
  # which made sh reject "set -e" on the first try.
  user_data = replace(<<-EOF
    set -e
    fallocate -l 2G /swapfile && chmod 600 /swapfile && mkswap /swapfile && swapon /swapfile
    echo '/swapfile none swap sw 0 0' >> /etc/fstab
    curl -fsSL https://get.docker.com | sh
    usermod -aG docker ubuntu
  EOF
  , "\r", "")
}

# The firewall. Defining it replaces Lightsail's defaults, so only these ports are open.
resource "aws_lightsail_instance_public_ports" "app" {
  instance_name = aws_lightsail_instance.app.name

  port_info {
    protocol   = "tcp"
    from_port  = 80
    to_port    = 80
    cidrs      = ["0.0.0.0/0"] # written out: AWS reports these defaults back,
    ipv6_cidrs = ["::/0"]      # so leaving them unset made every plan rebuild the firewall
  }

  port_info {
    protocol   = "tcp"
    from_port  = 443
    to_port    = 443
    cidrs      = ["0.0.0.0/0"] # written out: AWS reports these defaults back,
    ipv6_cidrs = ["::/0"]      # so leaving them unset made every plan rebuild the firewall
  }

  # SSH only from Lightsail's browser terminal, not the whole internet.
  port_info {
    protocol          = "tcp"
    from_port         = 22
    to_port           = 22
    cidr_list_aliases = ["lightsail-connect"]
    cidrs             = []
    ipv6_cidrs        = []
  }
}

# A fixed public IP, so the DNS record for the agent never has to change.
# Free while attached to a server; charged if it's left unattached.
resource "aws_lightsail_static_ip" "app" {
  name = "puck-luck-ip"
}

resource "aws_lightsail_static_ip_attachment" "app" {
  static_ip_name = aws_lightsail_static_ip.app.name
  instance_name  = aws_lightsail_instance.app.name

  # A new server keeps the same name, so Terraform wouldn't see that the IP fell
  # off when the old one was deleted. This reattaches it whenever the server is replaced.
  lifecycle {
    replace_triggered_by = [aws_lightsail_instance.app]
  }
}

output "public_ip" {
  value = aws_lightsail_static_ip.app.ip_address
}
