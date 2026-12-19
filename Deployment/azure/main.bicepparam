// Example parameters for main.bicep. Keep the secrets out of this file: pass them on the command line, e.g.
//   az deployment group create -g versioneer -f main.bicep -p main.bicepparam \
//     -p signingKey="$(cat signing.pem)" postgresAdminPassword="$(openssl rand -base64 24)"
using 'main.bicep'

param name = 'versioneer'
param image = 'ghcr.io/sundews/versioneer:latest'
param adminPublicKey = readEnvironmentVariable('VERSIONEER_ADMIN_PUBLIC_KEY', '')
param signingKey = readEnvironmentVariable('VERSIONEER_SIGNING_KEY', '')
param postgresAdminPassword = readEnvironmentVariable('VERSIONEER_POSTGRES_PASSWORD', '')
