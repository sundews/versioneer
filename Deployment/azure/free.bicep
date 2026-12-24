// Versioneer on Azure within the free allowances: one small Azure Container App and an Azure SQL database of the free
// offer, which both sleep while nobody uses them. For a trial or a few repositories; the setup that is always on is
// main.bicep, with PostgreSQL. The steps are in Documentation/azure-free.md:
//
//   az deployment group create -g versioneer -p Deployment/azure/free.bicepparam
//
// No virtual network and no log workspace: they cost something, or can.

@description('Prefix for the resource names, and the first part of the server\'s address.')
@minLength(3)
@maxLength(20)
param name string = 'versioneer'

@description('Where the resources go. The first free database of a subscription decides the region of all of them.')
param location string = resourceGroup().location

@description('The server image. It must be public. A fixed tag (sha-...) makes a new deployment start the image it names.')
param image string

@description('The database server\'s administrator.')
param sqlAdminLogin string = 'versioneer'

@description('The administrator\'s password: long and random, since any Azure service may try to sign in.')
@minLength(20)
@secure()
param sqlAdminPassword string

@description('The ECDSA P-256 private key that signs access tokens (PEM, from vnr key generate).')
@secure()
param signingKey string

@description('The bootstrap admin\'s public key (PEM).')
param adminPublicKey string

@description('0 lets the server sleep after about 5 minutes without requests, which keeps it within the free grant; the next request waits for it to start. 1 keeps it running, which costs money.')
@minValue(0)
@maxValue(1)
param minReplicas int = 0

resource sqlServer 'Microsoft.Sql/servers@2023-08-01' = {
  name: '${name}-${uniqueString(resourceGroup().id)}' // unique in all of Azure
  location: location
  properties: {
    administratorLogin: sqlAdminLogin
    administratorLoginPassword: sqlAdminPassword
    minimalTlsVersion: '1.2'
    publicNetworkAccess: 'Enabled'
  }
}

// Without a virtual network the app has no fixed address: this rule lets in Azure's own addresses, also those of other
// customers. The password keeps them out.
resource azureAddresses 'Microsoft.Sql/servers/firewallRules@2023-08-01' = {
  parent: sqlServer
  name: 'AllowAllWindowsAzureIps'
  properties: {
    startIpAddress: '0.0.0.0'
    endIpAddress: '0.0.0.0'
  }
}

// The free offer: 100,000 vCore seconds a month, and AutoPause stops the database when they are used instead of billing.
resource database 'Microsoft.Sql/servers/databases@2023-08-01' = {
  parent: sqlServer
  name: 'versioneer'
  location: location
  sku: {
    name: 'GP_S_Gen5'
    tier: 'GeneralPurpose'
    family: 'Gen5'
    capacity: 2
  }
  properties: {
    createMode: 'Default'
    maxSizeBytes: 34359738368
    requestedBackupStorageRedundancy: 'Local'
    useFreeLimit: true
    freeLimitExhaustionBehavior: 'AutoPause'
  }
}

var connectionString = 'Server=tcp:${sqlServer.properties.fullyQualifiedDomainName},1433;Database=${database.name};User ID=${sqlAdminLogin};Password="${replace(sqlAdminPassword, '"', '""')}";Encrypt=True;Connect Timeout=30;Max Pool Size=20'

resource environment 'Microsoft.App/managedEnvironments@2024-03-01' = {
  name: '${name}-env'
  location: location
  properties: {
    // No appLogsConfiguration: logs are only streamed (az containerapp logs show), not stored.
    workloadProfiles: [
      {
        name: 'Consumption'
        workloadProfileType: 'Consumption'
      }
    ]
  }
}

resource app 'Microsoft.App/containerApps@2024-03-01' = {
  name: name
  location: location
  properties: {
    environmentId: environment.id
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: {
        external: true
        targetPort: 8080
        transport: 'http'
        allowInsecure: false
      }
      secrets: [
        {
          name: 'connection-string'
          value: connectionString
        }
        {
          name: 'signing-key'
          value: signingKey
        }
        {
          name: 'admin-public-key'
          value: adminPublicKey
        }
      ]
    }
    template: {
      containers: [
        {
          name: 'versioneer'
          image: image
          resources: {
            cpu: json('0.25')
            memory: '0.5Gi'
          }
          env: [
            {
              name: 'Versioneer__Database__Provider'
              value: 'sqlserver'
            }
            {
              name: 'ConnectionStrings__Versioneer'
              secretRef: 'connection-string'
            }
            {
              // The database takes about a minute to wake up.
              name: 'Versioneer__Database__StartupTimeoutSeconds'
              value: '180'
            }
            {
              name: 'Versioneer__Auth__SigningKey'
              secretRef: 'signing-key'
            }
            {
              name: 'Versioneer__Admin__PublicKey'
              secretRef: 'admin-public-key'
            }
            {
              name: 'Versioneer__PublicUrl'
              value: 'https://${name}.${environment.properties.defaultDomain}'
            }
            {
              // Changed secrets alone start no new revision; this makes the app start again with them.
              name: 'VERSIONEER_SECRETS_VERSION'
              value: uniqueString(sqlAdminPassword, signingKey, adminPublicKey)
            }
            {
              // Only the environment's ingress can reach the container, from an address Azure doesn't document, so
              // every sender is trusted; the client is the last address the ingress added.
              name: 'Versioneer__ForwardedHeaders__KnownNetworks__0'
              value: '0.0.0.0/0'
            }
            {
              name: 'Versioneer__Oidc__Issuers__0__Name'
              value: 'github'
            }
            {
              name: 'Versioneer__Oidc__Issuers__0__Issuer'
              value: 'https://token.actions.githubusercontent.com'
            }
            {
              name: 'Versioneer__Oidc__Issuers__0__Kind'
              value: 'github'
            }
          ]
          probes: [
            {
              // The server listens once the database has answered.
              type: 'Startup'
              httpGet: {
                path: '/health/live'
                port: 8080
              }
              periodSeconds: 12
              failureThreshold: 10 // Azure's maximum
            }
            {
              type: 'Liveness'
              httpGet: {
                path: '/health/live'
                port: 8080
              }
            }
            {
              // Not /health/ready, which asks the database every few seconds: it would use up the free allowance.
              type: 'Readiness'
              httpGet: {
                path: '/health/live'
                port: 8080
              }
            }
          ]
        }
      ]
      scale: {
        minReplicas: minReplicas
        maxReplicas: 1
        rules: [
          {
            name: 'http'
            http: {
              metadata: {
                concurrentRequests: '100'
              }
            }
          }
        ]
      }
    }
  }
  dependsOn: [
    azureAddresses
  ]
}

@description('The server\'s URL.')
output url string = 'https://${app.properties.configuration.ingress.fqdn}'
