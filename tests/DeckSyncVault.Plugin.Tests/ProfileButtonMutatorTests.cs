using System.Text.Json;
using DeckSyncVault.Plugin.HostStorage;
using NUnit.Framework;

namespace DeckSyncVault.Plugin.Tests;

[TestFixture]
public sealed class ProfileButtonMutatorTests
{
	[Test]
	public async Task Inserts_new_action_button_preserving_existing_profile_and_folder_fields()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		// Add a profile with an extra unknown field and an existing widget at (0,0).
		var profileJson =
			"""
			{
			  "id": "78431ebb-0ebd-4767-86ca-3ba89997f6b0",
			  "name": "Main",
			  "order": 0,
			  "layoutType": "Grid",
			  "defaultColumns": 5,
			  "defaultRows": 3,
			  "defaultBackgroundColor": "#111111",
			  "customFutureProperty": "preserve-me",
			  "folders": [
			    {
			      "id": "folder-root",
			      "name": "Home",
			      "order": 0,
			      "isDefault": true,
			      "parentId": null,
			      "backgroundColor": null,
			      "widgetSpacing": 8,
			      "widgetBorderRadius": 8,
			      "createdAt": "2026-12-11T00:00:00Z",
			      "widgets": [
			        {
			          "id": "existing-widget-1",
			          "type": "ActionButton",
			          "positionX": 0,
			          "positionY": 0,
			          "width": 1,
			          "height": 1,
			          "data": "{\"label\":\"Occupied\"}",
			          "isPinned": false,
			          "pinScope": "Profile"
			        }
			      ]
			    }
			  ]
			}
			""";
		fixture.WriteFileUnderData("profiles/78431ebb-0ebd-4767-86ca-3ba89997f6b0.json", profileJson);

		var mutation = await ProfileButtonMutator.PrepareTestButtonUpdateAsync(
			fixture.DataDirectory,
			new TestButtonUpdateRequest(Label: "Sync Proof", BackgroundColor: "#16a34a"));

		Assert.Multiple(() =>
		{
			Assert.That(mutation.CreatedNew, Is.True);
			Assert.That(mutation.ProfileId, Is.EqualTo("78431ebb-0ebd-4767-86ca-3ba89997f6b0"));
			Assert.That(mutation.FolderId, Is.EqualTo("folder-root"));
			Assert.That(mutation.PositionX, Is.EqualTo(1));
			Assert.That(mutation.PositionY, Is.EqualTo(0));
			Assert.That(mutation.ProfileFileRelativePath, Is.EqualTo("profiles/78431ebb-0ebd-4767-86ca-3ba89997f6b0.json"));
			Assert.That(mutation.FileChange.Content, Is.Not.Null);
		});

		await HostSchemaGuard.ValidateProfileJsonAsync(
			mutation.FileChange.Content!.Value,
			"78431ebb-0ebd-4767-86ca-3ba89997f6b0.json");

		using var doc = JsonDocument.Parse(mutation.FileChange.Content.Value);
		var root = doc.RootElement;
		Assert.That(root.GetProperty("customFutureProperty").GetString(), Is.EqualTo("preserve-me"));
		Assert.That(root.GetProperty("layoutType").GetString(), Is.EqualTo("Grid"));

		var widgets = root.GetProperty("folders")[0].GetProperty("widgets");
		Assert.That(widgets.GetArrayLength(), Is.EqualTo(2));
		Assert.That(widgets[0].GetProperty("id").GetString(), Is.EqualTo("existing-widget-1"));

		var inserted = widgets[1];
		Assert.Multiple(() =>
		{
			Assert.That(inserted.GetProperty("id").GetString(), Is.EqualTo(ProfileButtonMutator.DefaultTestButtonId));
			Assert.That(inserted.GetProperty("type").GetString(), Is.EqualTo("ActionButton"));
			Assert.That(inserted.GetProperty("positionX").GetInt32(), Is.EqualTo(1));
			Assert.That(inserted.GetProperty("positionY").GetInt32(), Is.EqualTo(0));
			Assert.That(inserted.GetProperty("width").GetInt32(), Is.EqualTo(1));
			Assert.That(inserted.GetProperty("height").GetInt32(), Is.EqualTo(1));
		});

		using var dataDoc = JsonDocument.Parse(inserted.GetProperty("data").GetString()!);
		Assert.That(dataDoc.RootElement.GetProperty("label").GetString(), Is.EqualTo("Sync Proof"));
		Assert.That(dataDoc.RootElement.GetProperty("backgroundColor").GetString(), Is.EqualTo("#16a34a"));
	}

	[Test]
	public async Task Updates_existing_action_button_preserving_extra_data_fields()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		var profileJson =
			$$"""
			{
			  "id": "78431ebb-0ebd-4767-86ca-3ba89997f6b0",
			  "name": "Main",
			  "order": 0,
			  "layoutType": "Grid",
			  "defaultColumns": 5,
			  "defaultRows": 3,
			  "folders": [
			    {
			      "id": "folder-root",
			      "name": "Home",
			      "order": 0,
			      "isDefault": true,
			      "widgets": [
			        {
			          "id": "{{ProfileButtonMutator.DefaultTestButtonId}}",
			          "type": "ActionButton",
			          "positionX": 2,
			          "positionY": 1,
			          "width": 1,
			          "height": 1,
			          "data": "{\"label\":\"Old\",\"flows\":[{\"trigger\":\"onShortPress\"}]}",
			          "isPinned": true,
			          "pinScope": "Profile"
			        }
			      ]
			    }
			  ]
			}
			""";
		fixture.WriteFileUnderData("profiles/78431ebb-0ebd-4767-86ca-3ba89997f6b0.json", profileJson);

		var mutation = await ProfileButtonMutator.PrepareTestButtonUpdateAsync(
			fixture.DataDirectory,
			new TestButtonUpdateRequest(Label: "Updated Label"));

		Assert.Multiple(() =>
		{
			Assert.That(mutation.CreatedNew, Is.False);
			Assert.That(mutation.PositionX, Is.EqualTo(2));
			Assert.That(mutation.PositionY, Is.EqualTo(1));
		});

		using var doc = JsonDocument.Parse(mutation.FileChange.Content!.Value);
		var widget = doc.RootElement.GetProperty("folders")[0].GetProperty("widgets")[0];
		Assert.That(widget.GetProperty("isPinned").GetBoolean(), Is.True);

		using var dataDoc = JsonDocument.Parse(widget.GetProperty("data").GetString()!);
		Assert.That(dataDoc.RootElement.GetProperty("label").GetString(), Is.EqualTo("Updated Label"));
		Assert.That(dataDoc.RootElement.GetProperty("flows").GetArrayLength(), Is.EqualTo(1));
	}

	[Test]
	public void Rejects_out_of_bounds_coordinates_and_secret_labels()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
			ProfileButtonMutator.PrepareTestButtonUpdateAsync(
				fixture.DataDirectory,
				new TestButtonUpdateRequest(PositionX: 99, PositionY: 0)));

		var leakedToken = string.Concat("ghp_", new string('Z', 36));
		Assert.ThrowsAsync<SnapshotLeakDetectedException>(() =>
			ProfileButtonMutator.PrepareTestButtonUpdateAsync(
				fixture.DataDirectory,
				new TestButtonUpdateRequest(Label: leakedToken)));

		Assert.ThrowsAsync<SnapshotLeakDetectedException>(() =>
			ProfileButtonMutator.PrepareTestButtonUpdateAsync(
				fixture.DataDirectory,
				new TestButtonUpdateRequest(ProfileId: leakedToken)));

		Assert.ThrowsAsync<SnapshotLeakDetectedException>(() =>
			ProfileButtonMutator.PrepareTestButtonUpdateAsync(
				fixture.DataDirectory,
				new TestButtonUpdateRequest(FolderId: "password=\"supersecret123\"")));
	}

	[Test]
	public void Throws_host_version_mismatch_when_profile_contains_numeric_widget_id()
	{
		using var fixture = new MacroDeckFixtureBuilder()
			.WithStandardLayout()
			.WithSupported312Migrations();

		var numericWidgetIdProfile =
			"""
			{
			  "id": "78431ebb-0ebd-4767-86ca-3ba89997f6b0",
			  "name": "Main",
			  "order": 0,
			  "layoutType": "Grid",
			  "defaultColumns": 5,
			  "defaultRows": 3,
			  "folders": [
			    {
			      "id": "folder-root",
			      "name": "Home",
			      "order": 0,
			      "isDefault": true,
			      "widgets": [
			        {
			          "id": 12345,
			          "type": "ActionButton",
			          "positionX": 0,
			          "positionY": 0,
			          "width": 1,
			          "height": 1,
			          "data": "{\"label\":\"Numeric\"}"
			        }
			      ]
			    }
			  ]
			}
			""";
		fixture.WriteFileUnderData("profiles/78431ebb-0ebd-4767-86ca-3ba89997f6b0.json", numericWidgetIdProfile);

		Assert.ThrowsAsync<HostVersionMismatchException>(() =>
			ProfileButtonMutator.PrepareTestButtonUpdateAsync(
				fixture.DataDirectory,
				new TestButtonUpdateRequest(Label: "Should Fail Schema")));
	}
}
