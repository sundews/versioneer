// Parameters for free.bicep, read from environment variables so that no secret is in a file or on a command line.
// Documentation/azure-free.md sets them.
using 'free.bicep'

param name = 'versioneer'
param image = readEnvironmentVariable('VERSIONEER_IMAGE')
param sqlAdminPassword = readEnvironmentVariable('VERSIONEER_SQL_PASSWORD')
param signingKey = readEnvironmentVariable('VERSIONEER_SIGNING_KEY')
param adminPublicKey = readEnvironmentVariable('VERSIONEER_ADMIN_PUBLIC_KEY')
