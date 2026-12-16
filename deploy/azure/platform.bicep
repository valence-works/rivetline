param location string = resourceGroup().location
param postgresName string = 'pg-rivetline-preview'
param postgresSku string = 'Standard_B2s'
param postgresLocation string = location
@secure()
param databasePassword string

resource storage 'Microsoft.Storage/storageAccounts@2023-05-01' existing = {
  name: 'strivetlinepreview'
}
resource vault 'Microsoft.KeyVault/vaults@2023-07-01' existing = {
  name: 'kv-rivetline-preview'
}
resource network 'Microsoft.Network/virtualNetworks@2024-05-01' = {
  name: 'vnet-rivetline-preview'
  location: location
  properties: {
    addressSpace: {
      addressPrefixes: ['10.211.0.0/20']
    }
    subnets: [
      {
        name: 'apps'
        properties: {
          addressPrefix: '10.211.0.0/23'
          delegations: [
            {
              name: 'ContainerApps'
              properties: {
                serviceName: 'Microsoft.App/environments'
              }
            }
          ]
        }
      }
      {
        name: 'postgres'
        properties: {
          addressPrefix: '10.211.3.0/27'
          delegations: [
            {
              name: 'PostgreSQL'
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
resource environment 'Microsoft.App/managedEnvironments@2025-01-01' = {
  name: 'aca-rivetline-preview'
  location: location
  properties: {
    appLogsConfiguration: {
      destination: 'azure-monitor'
    }
    vnetConfiguration: {
      infrastructureSubnetId: resourceId('Microsoft.Network/virtualNetworks/subnets', network.name, 'apps')
      internal: false
    }
    workloadProfiles: [
      {
        name: 'Consumption'
        workloadProfileType: 'Consumption'
      }
    ]
  }
}

var remoteDatabase = postgresLocation != location
resource dataNetwork 'Microsoft.Network/virtualNetworks@2024-05-01' = if (remoteDatabase) {
  name: 'vnet-rivetline-preview-db'
  location: postgresLocation
  properties: {
    addressSpace: {
      addressPrefixes: ['10.212.0.0/24']
    }
    subnets: [
      {
        name: 'postgres'
        properties: {
          addressPrefix: '10.212.0.0/27'
          delegations: [
            {
              name: 'PostgreSQL'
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
resource webPeering 'Microsoft.Network/virtualNetworks/virtualNetworkPeerings@2024-05-01' = if (remoteDatabase) {
  parent: network
  name: 'postgres'
  properties: {
    allowVirtualNetworkAccess: true
    remoteVirtualNetwork: {
      id: dataNetwork.id
    }
  }
}
resource dataPeering 'Microsoft.Network/virtualNetworks/virtualNetworkPeerings@2024-05-01' = if (remoteDatabase) {
  parent: dataNetwork
  name: 'studio'
  properties: {
    allowVirtualNetworkAccess: true
    remoteVirtualNetwork: {
      id: network.id
    }
  }
}
resource postgresDns 'Microsoft.Network/privateDnsZones@2024-06-01' = {
  name: 'rivetline-preview.postgres.database.azure.com'
  location: 'global'
}
resource dnsLink 'Microsoft.Network/privateDnsZones/virtualNetworkLinks@2024-06-01' = {
  parent: postgresDns
  name: 'rivetline-preview'
  location: 'global'
  properties: {
    virtualNetwork: {
      id: network.id
    }
    registrationEnabled: false
  }
}

resource dataDnsLink 'Microsoft.Network/privateDnsZones/virtualNetworkLinks@2024-06-01' = if (remoteDatabase) {
  parent: postgresDns
  name: 'rivetline-preview-db'
  location: 'global'
  properties: {
    virtualNetwork: {
      id: dataNetwork.id
    }
    registrationEnabled: false
  }
}
resource postgres 'Microsoft.DBforPostgreSQL/flexibleServers@2024-08-01' = {
  name: postgresName
  location: postgresLocation
  sku: {
    name: postgresSku
    tier: 'Burstable'
  }
  properties: {
    administratorLogin: 'rivetlineadmin'
    administratorLoginPassword: databasePassword
    version: '17'
    network: {
      delegatedSubnetResourceId: resourceId('Microsoft.Network/virtualNetworks/subnets', remoteDatabase ? dataNetwork.name : network.name, 'postgres')
      privateDnsZoneArmResourceId: postgresDns.id
      publicNetworkAccess: 'Disabled'
    }
    storage: {
      storageSizeGB: 32
    }
    backup: {
      backupRetentionDays: 7
    }
  }
  dependsOn: [dnsLink, dataDnsLink, dataPeering, webPeering]
}
resource database 'Microsoft.DBforPostgreSQL/flexibleServers/databases@2024-08-01' = {
  parent: postgres
  name: 'rivetline'
  properties: {
    charset: 'UTF8'
    collation: 'en_US.utf8'
  }
}
resource batch 'Microsoft.Batch/batchAccounts@2024-07-01' = {
  name: 'batchrivetlinepreview'
  location: location
  properties: {
    poolAllocationMode: 'BatchService'
    publicNetworkAccess: 'Enabled'
    allowedAuthenticationModes: ['AAD']
  }
}
resource serviceBus 'Microsoft.ServiceBus/namespaces@2024-01-01' = {
  name: 'sb-rivetline-preview'
  location: location
  sku: {
    name: 'Standard'
    tier: 'Standard'
  }
  properties: {
    disableLocalAuth: true
    minimumTlsVersion: '1.2'
  }
}
resource queue 'Microsoft.ServiceBus/namespaces/queues@2024-01-01' = {
  parent: serviceBus
  name: 'builds'
  properties: {
    requiresDuplicateDetection: true
    duplicateDetectionHistoryTimeWindow: 'PT1M'
    lockDuration: 'PT5M'
    defaultMessageTimeToLive: 'P1D'
    maxDeliveryCount: 10
  }
}
resource registry 'Microsoft.ContainerRegistry/registries@2023-07-01' = {
  name: 'acrrivetlinepreview'
  location: location
  sku: {
    name: 'Basic'
  }
  properties: {
    adminUserEnabled: false
  }
}
resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'id-rivetline-preview'
  location: location
}

resource workspaceStorage 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: storage
  name: guid(storage.id, identity.id, 'blob-contributor')
  properties: {
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'ba92f5b4-2d11-453d-a403-e96b0029c9fe')
  }
}

resource vaultSecrets 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: vault
  name: guid(vault.id, identity.id, 'secret-officer')
  properties: {
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'b86a8fe4-44ce-4948-aee5-eccb2c155cd7')
  }
}

resource vaultCrypto 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: vault
  name: guid(vault.id, identity.id, 'crypto-encryption')
  properties: {
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'e147488a-f6f5-4113-8e2d-b22465e65bf6')
  }
}

resource brokerRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: queue
  name: guid(queue.id, identity.id, 'bus-data-owner')
  properties: {
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '090c5cfd-751d-490a-894a-3ce6f1109419')
  }
}

resource batchRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: batch
  name: guid(batch.id, identity.id, 'batch-data-contributor')
  properties: {
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '6aaa78f1-f7de-44ca-8722-c64a23943cae')
  }
}

resource registryRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: registry
  name: guid(registry.id, identity.id, 'acr-pull')
  properties: {
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '7f951dda-4ed3-4680-a7ca-43fe172d538d')
  }
}

resource databaseSecret 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: vault
  name: 'studio-database'
  properties: {
    value: 'Host=${postgres.properties.fullyQualifiedDomainName};Username=rivetlineadmin;Password=${databasePassword};Database=${database.name}'
  }
}
resource keyringKey 'Microsoft.KeyVault/vaults/keys@2023-07-01' = {
  parent: vault
  name: 'studio-cookie-keys'
  properties: {
    kty: 'RSA'
    keySize: 2048
    keyOps: ['wrapKey', 'unwrapKey']
  }
}

output environmentId string = environment.id
output webOrigin string = 'https://rivetline-preview.${environment.properties.defaultDomain}'
output registryHost string = registry.properties.loginServer
output identityId string = identity.id
output identityClientId string = identity.properties.clientId
output batchEndpoint string = 'https://${batch.properties.accountEndpoint}'
