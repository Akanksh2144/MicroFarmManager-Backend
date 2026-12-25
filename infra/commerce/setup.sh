#!/usr/bin/env bash
# Sets up the commerce API in AWS. Run it in AWS CloudShell, in the Mumbai region:
#   bash infra/commerce/setup.sh
# It creates only commerce resources, asks before creating anything, and never prints a secret.
# It is safe to run again.
set -euo pipefail

REGION=ap-south-1
STACK=commerce-api
PREFIX=/commerce/api
LIVE_REF=dsoewwgokqzjlsvfgcei
export AWS_REGION=$REGION AWS_DEFAULT_REGION=$REGION AWS_PAGER=""
cd "$(dirname "$0")"

stop() { echo "Stopped: $1" >&2; exit 1; }

ask_secret() { # prompt -> REPLY, not shown while typing
  read -rsp "$1: " REPLY; echo
  [ -n "$REPLY" ] || stop "nothing was entered."
}

exists() {
  [ -n "$(aws ssm describe-parameters --parameter-filters "Key=Name,Values=$PREFIX/$1" --query 'Parameters[].Name' --output text)" ]
}

save() { # name, value
  aws ssm put-parameter --name "$PREFIX/$1" --type SecureString --value "$2" --overwrite > /dev/null
  echo "Saved $PREFIX/$1"
}

wants() { # name -> true when it should be entered
  exists "$1" || return 0
  read -rp "$1 is already saved. Replace it? [y/N] " answer
  [ "$answer" = y ]
}

echo "AWS account: $(aws sts get-caller-identity --query Account --output text), region: $REGION"
read -rp "Commerce Supabase address (https://....supabase.co): " SUPABASE_URL
SUPABASE_URL=${SUPABASE_URL%/}
[[ $SUPABASE_URL =~ ^https://([a-z0-9]{20})\.supabase\.co$ ]] || stop "that isn't a Supabase project address."
REF=${BASH_REMATCH[1]}
[ "$REF" != "$LIVE_REF" ] || stop "that is the live farm's project."

VPC=$(aws ec2 describe-vpcs --filters Name=is-default,Values=true --query 'Vpcs[0].VpcId' --output text)
[ "$VPC" != None ] || stop "this account has no default network. Tell Claude, so the setup can create one."
SUBNETS=$(aws ec2 describe-subnets --filters "Name=vpc-id,Values=$VPC" Name=map-public-ip-on-launch,Values=true \
  --query 'Subnets[].SubnetId' --output text | tr '\t' ',')
[ -n "$SUBNETS" ] || stop "the default network has no public subnets."

# Leave the provider alone when something else made it; keep it when this stack did.
PROVIDER=true
if aws iam list-open-id-connect-providers --query 'OpenIDConnectProviderList[].Arn' --output text | grep -q token.actions.githubusercontent.com; then
  if ! aws cloudformation describe-stack-resource --stack-name "$STACK" --logical-resource-id GitHubProvider > /dev/null 2>&1; then
    PROVIDER=false
  fi
fi

cat <<TEXT

This creates, for commerce only:
  - one small server (0.25 CPU, 1 GB, Fargate Spot), starting switched off
  - a private image store, a log, and two roles limited to commerce
  - three encrypted settings under $PREFIX/

Expected cost once running: about 7 US dollars a month (roughly 3.50 for the server and
3.65 for its internet address), plus a little for logs and image storage. Spot prices move.
The live farm's server, settings and images are not changed.

TEXT
read -rp "Create it? Type yes: " answer
[ "$answer" = yes ] || stop "nothing was created."

if wants ConnectionStrings__Postgres; then
  read -rp "Session pooler host from Supabase (aws-...pooler.supabase.com): " DB_HOST
  [[ $DB_HOST =~ ^[a-z0-9.-]+\.pooler\.supabase\.com$ ]] || stop "that isn't a Supabase pooler host."
  ask_secret "Password you set for mfm_api"
  [[ $REPLY =~ ^[A-Za-z0-9_-]{24,}$ ]] || stop "use a password of 24 or more letters, digits, - or _."
  save ConnectionStrings__Postgres "Host=$DB_HOST;Port=5432;Database=postgres;Username=mfm_api.$REF;Password=$REPLY;SslMode=Require"
fi

# Never replaced: saved brand keys could not be opened with a new one.
if exists Integrations__EncryptionKey; then
  echo "Keeping the existing encryption key."
else
  save Integrations__EncryptionKey "$(openssl rand -base64 32)"
fi

if wants TunnelToken; then
  ask_secret "Cloudflare token for the commerce tunnel"
  save TunnelToken "$REPLY"
fi
unset REPLY

aws cloudformation deploy --stack-name "$STACK" --template-file stack.yml \
  --capabilities CAPABILITY_NAMED_IAM --no-fail-on-empty-changeset \
  --parameter-overrides "VpcId=$VPC" "SubnetIds=$SUBNETS" "SupabaseUrl=$SUPABASE_URL" "CreateGitHubProvider=$PROVIDER"

echo
echo "Done. Save this in the backend repo on GitHub as the variable COMMERCE_AWS_ROLE_ARN:"
aws cloudformation describe-stacks --stack-name "$STACK" --query "Stacks[0].Outputs[?OutputKey=='DeployRoleArn'].OutputValue" --output text
