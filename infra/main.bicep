// Cosmos DB for the FHIR Patient API: serverless account + the `fhir`
// database + the `fhir` container partitioned by /resourceType.
// The Functions app reads the connection string from its application
// settings (Cosmos:ConnectionString) — see README.md.
//
// Deploy:
//   az deployment group create --resource-group <rg> --template-file main.bicep \
//     --parameters cosmosAccountName=<unique-name>
// Then copy the primary key into the Function App setting:
//   az cosmosdb keys list --name <account> --resource-group <rg> \
//     --query primaryMasterKey -o tsv
//   # Cosmos:ConnectionString =
//   #   AccountEndpoint=https://<account>.documents.azure.com:443/;AccountKey=<key>

@description('Azure region for all resources.')
param location string = resourceGroup().location

@description('Globally unique Cosmos DB account name (lowercase, 3-44 chars).')
param cosmosAccountName string

@description('Cosmos database name. The app defaults to "fhir".')
param databaseName string = 'fhir'

@description('Cosmos container name, partitioned by /resourceType. The app defaults to "fhir".')
param containerName string = 'fhir'

resource cosmos 'Microsoft.DocumentDB/databaseAccounts@2024-11-15' = {
  name: cosmosAccountName
  location: location
  kind: 'GlobalDocumentDB'
  properties: {
    databaseAccountOfferType: 'Standard'
    // Serverless: pay per request, no provisioned RU/s — right-sized for
    // a portfolio project. Remove this capability for provisioned throughput.
    capabilities: [
      {
        name: 'EnableServerless'
      }
    ]
    locations: [
      {
        locationName: location
        failoverPriority: 0
        isZoneRedundant: false
      }
    ]
  }
}

resource database 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases@2024-11-15' = {
  parent: cosmos
  name: databaseName
  properties: {
    resource: {
      id: databaseName
    }
  }
}

resource container 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers@2024-11-15' = {
  parent: database
  name: containerName
  properties: {
    resource: {
      id: containerName
      partitionKey: {
        paths: [
          '/resourceType'
        ]
        kind: 'Hash'
      }
    }
  }
}

output cosmosEndpoint string = cosmos.properties.documentEndpoint
output cosmosAccountName string = cosmos.name
