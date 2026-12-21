param location string = resourceGroup().location
param identityId string
param identityClientId string
param environmentId string
param registryHost string
param image string
param batchEndpoint string
param batchVmSize string = 'Standard_D2s_v3'
param workerImageBlob string
param workerGalleryImage string = ''
param predictiveWorkers bool = false
param applicationLibrary bool = false
param gitSync bool = false
param registryPublishing bool = false
param registryBases bool = false
param privateFeeds bool = false
param connectionWorkspaces string = ''
param publicOrigin string
param oidcIssuer string
param oidcClientId string
param approvedFeeds array = [
  'https://api.nuget.org/v3/index.json'
  'https://f.feedz.io/elsa-workflows/elsa-4/nuget/index.json'
]
param approvedBaseImages array = [
  'docker.io/elsaworkflows/elsa-foundation-host@sha256:ee76cc5d39274a05951f27869e5a05efef380b20e667e2bb604e822e99e575af'
  'docker.io/elsaworkflows/elsa-studio-foundation@sha256:15ae3dd1d2029883b9be0a5c4b276a6de2736266f888ee34e64ac545756b6565'
]

resource storage 'Microsoft.Storage/storageAccounts@2023-05-01' existing = {
  name: 'strivetlinepreview'
}
resource vault 'Microsoft.KeyVault/vaults@2023-07-01' existing = {
  name: 'kv-rivetline-preview'
}
var vaultUri = vault.properties.vaultUri
var hostedFeeds = [for (feed, index) in approvedFeeds: {
  name: 'Cloud__ApprovedFeedEndpoints__${index}'
  value: feed
}]

var hostedImages = [for (imageRef, index) in approvedBaseImages: {
  name: 'Cloud__ApprovedBaseImages__${index}'
  value: imageRef
}]

resource application 'Microsoft.App/containerApps@2025-01-01' = {
  name: 'rivetline-preview'
  location: location
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${identityId}': {}
    }
  }
  properties: {
    managedEnvironmentId: environmentId
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: {
        external: true
        allowInsecure: false
        targetPort: 8080
        transport: 'auto'
      }
      registries: [
        {
          server: registryHost
          identity: identityId
        }
      ]
      secrets: [
        {
          name: 'oidc-secret'
          keyVaultUrl: '${vaultUri}secrets/studio-oidc'
          identity: identityId
        }
        {
          name: 'database'
          keyVaultUrl: '${vaultUri}secrets/studio-database'
          identity: identityId
        }
      ]
    }
    template: {
      containers: [
        {
          name: 'studio'
          image: image
          env: concat([
            { name: 'Cloud__Enabled', value: 'true' }
            { name: 'Cloud__ApplicationLibrary', value: string(applicationLibrary) }
            { name: 'Cloud__Issuer', value: oidcIssuer }
            { name: 'Cloud__ClientId', value: oidcClientId }
            { name: 'Cloud__ClientSecret', secretRef: 'oidc-secret' }
            { name: 'Cloud__Database', secretRef: 'database' }
            { name: 'Cloud__PublicOrigin', value: publicOrigin }
            { name: 'Cloud__WorkspaceRoot', value: '/tmp/workspaces' }
            { name: 'Cloud__StorageEndpoint', value: storage.properties.primaryEndpoints.blob }
            { name: 'Cloud__KeyVault', value: vaultUri }
            { name: 'Cloud__KeyVaultKey', value: '${vaultUri}keys/studio-cookie-keys' }
            { name: 'Cloud__ManagedIdentityClientId', value: identityClientId }
            { name: 'Cloud__ServiceBus', value: 'sb-rivetline-preview.servicebus.windows.net' }
            { name: 'Cloud__BatchEndpoint', value: batchEndpoint }
            { name: 'Cloud__BatchVmSize', value: batchVmSize }
            { name: 'Cloud__WorkerImageBlob', value: workerImageBlob }
            { name: 'Cloud__WorkerGalleryImage', value: workerGalleryImage }
            { name: 'Cloud__PredictiveWorkers', value: string(predictiveWorkers) }
            { name: 'Cloud__GitSync', value: string(gitSync) }
            { name: 'Cloud__RegistryBases', value: string(registryBases) }
            { name: 'Cloud__PrivateFeeds', value: string(privateFeeds) }
            { name: 'Cloud__RegistryPublishing', value: string(registryPublishing) }
            { name: 'Cloud__ConnectionWorkspaces', value: connectionWorkspaces }
          ], hostedFeeds, hostedImages)
          resources: {
            cpu: json('1.0')
            memory: '2Gi'
          }
          probes: [
            {
              type: 'Readiness'
              httpGet: {
                path: '/health'
                port: 8080
              }
              periodSeconds: 10
            }
          ]
        }
      ]
      scale: {
        minReplicas: 1
        maxReplicas: 1
      }
    }
  }
}

output origin string = 'https://${application.properties.configuration.ingress.fqdn}'
