// Versioneer on Azure (plan §12, ADR 0008): Azure Container Apps in a virtual network, and Azure Database for
// PostgreSQL Flexible Server reached privately through its built-in PgBouncer. Deploy into a resource group:
//
//   az deployment group create -g versioneer -f main.bicep -p main.bicepparam
//
// The defaults are a small staging setup. For the public instance (plan §12.1): postgresSku Standard_D2ds_v5,
// postgresTier GeneralPurpose, postgresHighAvailability true, zoneRedundant true, minReplicas 2.

@description('Prefix for the resource names.')
@minLength(3)
@maxLength(20)
param name string = 'versioneer'

@description('Where the resources go.')
param location string = resourceGroup().location

@description('The server image, e.g. ghcr.io/sundews/versioneer:1.0.0. It must be public, or add a registry to the container app.')
param image string = 'ghcr.io/sundews/versioneer:latest'

@description('The public URL, when a custom domain is used. Empty: the container app\'s own URL.')
param publicUrl string = ''

@description('The ECDSA P-256 private key that signs access tokens (PEM, from vnr key generate).')
@secure()
param signingKey string

@description('The bootstrap admin\'s public key (PEM).')
param adminPublicKey string

@description('The PostgreSQL administrator.')
param postgresAdminLogin string = 'versioneer'

@description('The PostgreSQL administrator\'s password.')
@secure()
param postgresAdminPassword string

@description('The PostgreSQL compute size, e.g. Standard_B1ms (staging) or Standard_D2ds_v5.')
param postgresSku string = 'Standard_B1ms'

@allowed([
  'Burstable'
  'GeneralPurpose'
  'MemoryOptimized'
])
param postgresTier string = 'Burstable'

@description('A standby in another zone (needs GeneralPurpose or MemoryOptimized).')
param postgresHighAvailability bool = false

@description('Spread the container apps environment across zones.')
param zoneRedundant bool = false

@minValue(1)
param minReplicas int = 1

@minValue(1)
param maxReplicas int = 5

var appsSubnetPrefix = '10.40.0.0/23'
var databaseSubnetPrefix = '10.40.2.0/24'
// PgBouncer isn't available on the Burstable tier; there the server is reached directly.
var usePgBouncer = postgresTier != 'Burstable'
var postgresPort = usePgBouncer ? 6432 : 5432

resource logs 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: '${name}-logs'
  location: location
  properties: {
    sku: {
      name: 'PerGB2018'
    }
    retentionInDays: 30
  }
}

resource network 'Microsoft.Network/virtualNetworks@2024-05-01' = {
  name: '${name}-vnet'
  location: location
  properties: {
    addressSpace: {
      addressPrefixes: [
        '10.40.0.0/16'
      ]
    }
    subnets: [
      {
        name: 'apps'
        properties: {
          addressPrefix: appsSubnetPrefix
          delegations: [
            {
              name: 'apps'
              properties: {
                serviceName: 'Microsoft.App/environments'
              }
            }
          ]
        }
      }
      {
        name: 'database'
        properties: {
          addressPrefix: databaseSubnetPrefix
          delegations: [
            {
              name: 'database'
              properties: {
                serviceName: 'Microsoft.DBforPostgreSQL/flexibleServers'
              }
            }
          ]
        }
      }
    ]
  }
}

resource databaseDns 'Microsoft.Network/privateDnsZones@2024-06-01' = {
  name: '${name}.private.postgres.database.azure.com'
  location: 'global'
}

resource databaseDnsLink 'Microsoft.Network/privateDnsZones/virtualNetworkLinks@2024-06-01' = {
  parent: databaseDns
  name: '${name}-vnet'
  location: 'global'
  properties: {
    registrationEnabled: false
    virtualNetwork: {
      id: network.id
    }
  }
}

resource postgres 'Microsoft.DBforPostgreSQL/flexibleServers@2024-08-01' = {
  name: '${name}-db'
  location: location
  sku: {
    name: postgresSku
    tier: postgresTier
  }
  properties: {
    version: '17'
    administratorLogin: postgresAdminLogin
    administratorLoginPassword: postgresAdminPassword
    storage: {
      storageSizeGB: 32
      autoGrow: 'Enabled'
    }
    backup: {
      backupRetentionDays: 14
      geoRedundantBackup: 'Disabled'
    }
    highAvailability: {
      mode: postgresHighAvailability ? 'ZoneRedundant' : 'Disabled'
    }
    network: {
      delegatedSubnetResourceId: network.properties.subnets[1].id
      privateDnsZoneArmResourceId: databaseDns.id
      publicNetworkAccess: 'Disabled'
    }
  }
  dependsOn: [
    databaseDnsLink
  ]
}

resource database 'Microsoft.DBforPostgreSQL/flexibleServers/databases@2024-08-01' = {
  parent: postgres
  name: 'versioneer'
  properties: {
    charset: 'UTF8'
    collation: 'en_US.utf8'
  }
}

// The built-in PgBouncer on port 6432, in transaction mode: Versioneer only uses transaction-level advisory locks
// (plan §12.1).
resource pgbouncer 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = if (usePgBouncer) {
  parent: postgres
  name: 'pgbouncer.enabled'
  properties: {
    value: 'true'
    source: 'user-override'
  }
}

resource environment 'Microsoft.App/managedEnvironments@2024-03-01' = {
  name: '${name}-env'
  location: location
  properties: {
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: {
        customerId: logs.properties.customerId
        sharedKey: logs.listKeys().primarySharedKey
      }
    }
    vnetConfiguration: {
      infrastructureSubnetId: network.properties.subnets[0].id
      internal: false
    }
    workloadProfiles: [
      {
        name: 'Consumption'
        workloadProfileType: 'Consumption'
      }
    ]
    zoneRedundant: zoneRedundant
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
          value: 'Host=${postgres.properties.fullyQualifiedDomainName};Port=${postgresPort};Database=versioneer;Username=${postgresAdminLogin};Password=${postgresAdminPassword};SSL Mode=Require'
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
            cpu: json('0.5')
            memory: '1Gi'
          }
          env: [
            {
              name: 'ConnectionStrings__Versioneer'
              secretRef: 'connection-string'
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
              value: empty(publicUrl) ? 'https://${name}.${environment.properties.defaultDomain}' : publicUrl
            }
            {
              // Requests arrive through the environment's ingress, inside the apps subnet.
              name: 'Versioneer__ForwardedHeaders__KnownNetworks__0'
              value: appsSubnetPrefix
            }
          ]
          probes: [
            {
              type: 'Startup'
              httpGet: {
                path: '/health/live'
                port: 8080
              }
              periodSeconds: 6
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
              type: 'Readiness'
              httpGet: {
                path: '/health/ready'
                port: 8080
              }
            }
          ]
        }
      ]
      scale: {
        minReplicas: minReplicas
        maxReplicas: maxReplicas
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
    database
    pgbouncer
  ]
}

@description('The server\'s URL.')
output url string = 'https://${app.properties.configuration.ingress.fqdn}'
