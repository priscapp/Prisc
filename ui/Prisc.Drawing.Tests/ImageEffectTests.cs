using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Prisc.Drawing.Effects;
using Prisc.Drawing.Graphics;
using Xunit;
using static Prisc.Drawing.Tests.EffectFixture;

namespace Prisc.Drawing.Tests
{
    /// <summary>The effect list of an image: editing it, saving it (both ways between versions) and
    /// undoing it. Rendering is covered by ImageEffectRenderTests.</summary>
    public class ImageEffectTests
    {
        private static GraphicImage NewImage(string cursor = null) =>
            new GraphicImage(@"C:\does-not-exist\image.png", new Rect(0, 0, 100, 80), default, cursorFilePath: cursor,
                             cursorPosition: new PixelRect(1, 2, 3, 4), cursorVisible: cursor != null);

        private static GraphicImage RoundTrip(GraphicImage image) =>
            (GraphicImage)GraphicsSerializer.DeserializeFromUtf8Bytes(GraphicsSerializer.SerializeToUtf8Bytes(new GraphicBase[] { image }))[0];

        private static JsonObject ToJson(GraphicImage image) =>
            (JsonObject)JsonNode.Parse(GraphicsSerializer.SerializeToUtf8Bytes(new GraphicBase[] { image }))![0];

        private static GraphicImage FromJson(JsonObject json) =>
            (GraphicImage)GraphicsSerializer.DeserializeFromUtf8Bytes(Encoding.UTF8.GetBytes(new JsonArray(json.DeepClone()).ToJsonString()))[0];

        private static string[] Ids(GraphicImage image) => image.Effects.Select(e => e.Id).ToArray();

        // ---- the list ------------------------------------------------------------------------

        [AvaloniaFact]
        public void NewEffects_GoOnTop_AndCanBeReordered()
        {
            var img = NewImage("cursor.png");
            var a = Obscure(0, 0, 10, 10);
            var b = Obscure(5, 5, 10, 10, ObscureMode.Blur);
            img.AddEffect(a);
            img.AddEffect(b);
            Assert.Equal(new[] { "cursor", a.Id, b.Id }, Ids(img));

            img.MoveEffect("cursor", 2);
            Assert.Equal(new[] { a.Id, b.Id, "cursor" }, Ids(img));
            img.MoveEffect(b.Id, 0);
            Assert.Equal(new[] { b.Id, a.Id, "cursor" }, Ids(img));
            Assert.Equal(new[] { b.ToShape(), a.ToShape() }, img.ObscuredShapes);
        }

        [AvaloniaFact]
        public void SelectedEffect_HidesTheImageHandles_AndIsDroppedWithTheEffectOrTheImageSelection()
        {
            var img = NewImage();
            var a = Obscure(0, 0, 10, 10);
            img.AddEffect(a);
            img.IsSelected = true;
            Assert.True(img.ShowsHandles);

            img.SelectedEffectId = a.Id;
            Assert.Same(a, img.SelectedEffect);
            Assert.False(img.ShowsHandles);

            img.ReplaceEffect(a with { BlurRadius = 20 });
            Assert.Equal(20, ((ObscureEffect)img.SelectedEffect).BlurRadius);

            img.RemoveEffect(a.Id);
            Assert.Null(img.SelectedEffect);
            Assert.True(img.ShowsHandles);

            img.AddEffect(a);
            img.SelectedEffectId = a.Id;
            img.IsSelected = false;
            Assert.Null(img.SelectedEffect);
        }

        [AvaloniaFact]
        public void Cursor_HidesAndDeletes_ThroughTheImagesOwnToggle()
        {
            using var files = new EffectFixture();
            var img = NewImage(files.Write("cursor.png", 3, 4, (_, _) => Colors.Red));
            var cursor = img.Effects.Single();
            Assert.True(cursor.IsVisible(img));

            cursor.Delete(img);
            Assert.False(img.CursorVisible);
            Assert.False(cursor.IsVisible(img));
            Assert.Same(cursor, img.Effects.Single()); // it keeps its place

            cursor.SetVisible(img, true);
            Assert.True(img.CursorVisible);
        }

        [AvaloniaFact]
        public void EveryKind_IsRegisteredOnce_AndItsSettingsRoundTrip()
        {
            var concrete = typeof(ImageEffect).Assembly.GetTypes()
                                              .Where(t => typeof(ImageEffect).IsAssignableFrom(t) && !t.IsAbstract && t != typeof(UnknownEffect));
            Assert.Equal(concrete.OrderBy(t => t.Name), ImageEffectKinds.All.Select(k => k.Type).OrderBy(t => t.Name));
            Assert.Equal(ImageEffectKinds.All.Length, ImageEffectKinds.All.Select(k => k.Name).Distinct().Count());

            ImageEffect fill = new FillEffect { Color = Colors.Red };
            var color = fill.Kind.Settings.Single(s => s.Skill == Skill.Color);
            fill = color.With(fill, Colors.Lime);
            Assert.Equal(Colors.Lime, color.Get(fill));

            ImageEffect obscure = Obscure(0, 0, 1, 1);
            foreach (var s in obscure.Kind.Settings)
                Assert.Equal(obscure, s.With(obscure, s.Get(obscure)));
        }

        // ---- saving --------------------------------------------------------------------------

        [AvaloniaFact]
        public void Effects_RoundTrip_InOrder()
        {
            var img = NewImage("cursor.png");
            var fill = new FillEffect
            {
                Color = Color.Parse("#80FF0000"),
                Matched = Colors.White,
                MaskFile = @"C:\does-not-exist\fill-1.png",
                Region = new PixelRect(1, 2, 30, 40),
                Over = new[] { "a1", "b2" },
            };
            var obscure = Obscure(1.5, 2, 3, 4, ObscureMode.Blur) with { Hidden = true };
            img.AddEffect(fill);
            img.AddEffect(obscure);
            img.MoveEffect("cursor", 2);

            var loaded = RoundTrip(img);
            Assert.Equal(Ids(img), Ids(loaded));
            Assert.Equal(obscure, loaded.Effects[1]);
            var loadedFill = Assert.IsType<FillEffect>(loaded.Effects[0]);
            Assert.Equal(fill.Over, loadedFill.Over);
            Assert.Equal(fill, loadedFill with { Over = fill.Over });
            Assert.Null(loaded.SelectedEffect);

            // the exact shape on disk
            var json = ToJson(img)["effects"]!.AsArray();
            Assert.Equal(new[] { "kind", "color", "matched", "maskFile", "region", "over", "id", "hidden" }.OrderBy(n => n),
                         json[0]!.AsObject().Select(p => p.Key).OrderBy(n => n));
            Assert.Equal("fill", (string)json[0]!["kind"]);
            Assert.Equal("obscure", (string)json[1]!["kind"]);
            Assert.Equal("1.5,2", (string)json[1]!["p0"]);
            Assert.Equal("Blur", (string)json[1]!["mode"]);
        }

        [AvaloniaFact]
        public void OldSession_LoadsItsShapesAsEffects_AboveTheCursor()
        {
            var json = ToJson(NewImage("cursor.png"));
            json.Remove("effects");
            json["obscuredShapes"] = JsonNode.Parse("""
                [{"P0":"1,2","P1":"3,2","P2":"3,9","P3":"1,9","BlurRadius":12},
                 {"P0":"5,5","P1":"9,5","P2":"9,9","P3":"5,9","BlurRadius":4,"Mode":"Solid"}]
                """);

            var img = FromJson(json);
            Assert.Equal(new[] { "cursor", "legacy-1", "legacy-2" }, Ids(img)); // the same on every load
            var first = Assert.IsType<ObscureEffect>(img.Effects[1]);
            Assert.Equal((new Point(1, 2), new Point(3, 9), 12.0, ObscureMode.Mosaic), (first.P0, first.P2, first.BlurRadius, first.Mode));
            Assert.Equal(ObscureMode.Solid, ((ObscureEffect)img.Effects[2]).Mode);
        }

        // what a version from before effects declares for this field; it ignores "effects"
        private sealed record OldShape(string P0, string P1, string P2, string P3, double BlurRadius, string Mode);

        private sealed class OldImage
        {
            [System.Text.Json.Serialization.JsonPropertyName("obscuredShapes")]
            public OldShape[] ObscuredShapes { get; set; }
        }

        [AvaloniaFact]
        public void NewSession_TellsOlderVersionsEveryObscure_IncludingHiddenOnes()
        {
            var img = NewImage("cursor.png");
            img.AddEffect(Obscure(1, 2, 3, 4, ObscureMode.Blur, 6));
            img.AddEffect(new FillEffect { Color = Colors.Red });
            img.AddEffect(Obscure(10, 20, 30, 40) with { Hidden = true });

            var old = JsonSerializer.Deserialize<OldImage>(ToJson(img).ToJsonString());
            Assert.Equal(new[]
            {
                new OldShape("1,2", "4,2", "4,6", "1,6", 6, "Blur"),
                new OldShape("10,20", "40,20", "40,60", "10,60", 8, "Solid"),
            }, old.ObscuredShapes);
        }

        [AvaloniaFact]
        public void EffectList_WinsOverTheLegacyShapes()
        {
            var img = NewImage();
            img.AddEffect(Obscure(1, 2, 3, 4) with { Hidden = true });
            var json = ToJson(img);
            json["obscuredShapes"] = JsonNode.Parse("""[{"P0":"50,50","P1":"60,50","P2":"60,60","P3":"50,60","BlurRadius":8,"Mode":"Solid"}]""");

            var loaded = FromJson(json);
            Assert.Equal(img.Effects, loaded.Effects);
            Assert.Equal(img.ObscuredShapes, loaded.ObscuredShapes); // the stale field is rewritten
        }

        [AvaloniaTheory]
        [InlineData("""{"kind":"obscure","id":"x","p1":"4,2","p2":"4,6","p3":"1,6","blurRadius":8,"mode":"Solid"}""")]
        [InlineData("""{"kind":"obscure","id":"x","p0":"oops","p1":"4,2","p2":"4,6","p3":"1,6","mode":"Solid"}""")]
        [InlineData("""{"kind":"obscure","id":"x","p0":"1,2","p1":"4,2","p2":"4,6","p3":"1,6","mode":"Swirl"}""")]
        [InlineData("""{"id":"x"}""")]
        [InlineData("12")]
        [InlineData("null")]
        public void DamagedObscure_IsRecoveredFromTheLegacyShapes(string damaged)
        {
            var img = NewImage();
            img.AddEffect(Obscure(1, 2, 3, 4));
            img.AddEffect(Obscure(20, 20, 5, 5, ObscureMode.Blur));
            var json = ToJson(img);
            json["effects"]![0] = JsonNode.Parse(damaged);

            var loaded = FromJson(json);
            Assert.IsType<UnknownEffect>(loaded.Effects[0]);
            Assert.Equal(img.Effects[1], loaded.Effects[1]);
            Assert.Equal(img.ObscuredShapes[0], Assert.IsType<ObscureEffect>(loaded.Effects[2]).ToShape());
            Assert.Equal(3, loaded.Effects.Count);

            // saved and loaded again it does not multiply, and is still accounted for
            Assert.False(loaded.Effects[0].FailsClosed);
            var again = RoundTrip(loaded);
            Assert.Equal(Ids(loaded), Ids(again));
            Assert.False(again.Effects[0].FailsClosed);
        }

        [AvaloniaTheory]
        [InlineData("[]")]
        [InlineData("null")]
        [InlineData(null)] // the field is missing
        public void DamagedObscure_NotInTheLegacyShapesEither_BlacksOutTheImage(string legacy)
        {
            using var files = new EffectFixture();
            var img = files.Image(60, 40, Noise);
            img.AddEffect(Obscure(5, 5, 20, 20));
            var json = ToJson(img);
            json["effects"]![0]!["mode"] = "Swirl";
            json.Remove("obscuredShapes");
            if (legacy != null)
                json["obscuredShapes"] = JsonNode.Parse(legacy);

            foreach (var loaded in new[] { FromJson(json), RoundTrip(FromJson(json)) })
            {
                Assert.Equal("Unreadable obscured area", Assert.Single(loaded.Effects).DisplayName);
                Assert.Null(loaded.GetComposite());
                foreach (var v in MemoryMarshal.Cast<byte, uint>(Pixels(Export(loaded))))
                    Assert.Equal(0xFF000000, v);
            }

            // the user can still decide to see the image
            var opened = FromJson(json);
            opened.Effects[0].SetVisible(opened, false);
            Assert.Same(opened.ImageSource, opened.GetComposite());
            opened.Effects[0].Delete(opened);
            Assert.Same(opened.ImageSource, opened.GetComposite());
        }

        [AvaloniaFact]
        public void DamagedObscure_OverTheSameAreaAsAnother_IsAccountedFor()
        {
            var img = NewImage();
            img.AddEffect(Obscure(1, 2, 3, 4));
            img.AddEffect(Obscure(1, 2, 3, 4));
            var json = ToJson(img);
            json["effects"]![1]!["mode"] = "Swirl";
            Assert.All(FromJson(json).Effects.OfType<UnknownEffect>(), e => Assert.False(e.FailsClosed));

            json["obscuredShapes"]!.AsArray().RemoveAt(0); // now the one left is the other's
            Assert.True(FromJson(json).Effects[1].FailsClosed);
        }

        [AvaloniaTheory]
        [InlineData("""{"kind":"curves","id":"c1","hidden":true,"points":[{"id":"p","x":1.50},{"x":2}],"nested":{"a":null}}""")]
        [InlineData("""{"kind":"curves"}""")]
        public void UnknownKind_IsKept_AndWrittenBack(string future)
        {
            var img = NewImage();
            img.AddEffect(Obscure(1, 2, 3, 4));
            var json = ToJson(img);
            json["effects"]!.AsArray().Insert(0, JsonNode.Parse(future));

            var loaded = FromJson(json);
            var unknown = Assert.IsType<UnknownEffect>(loaded.Effects[0]);
            Assert.Equal("Unsupported effect", unknown.DisplayName);
            Assert.Equal(2, loaded.Effects.Count); // the obscure is accounted for, so nothing is re-added

            var written = ToJson(loaded)["effects"]![0]!.AsObject();
            foreach (var (name, value) in JsonNode.Parse(future)!.AsObject())
                Assert.True(JsonNode.DeepEquals(value, written[name]), name);

            unknown.SetVisible(loaded, true);
            Assert.False((bool)ToJson(loaded)["effects"]![0]!["hidden"]);
        }

        [AvaloniaFact]
        public void DuplicateIds_AreMadeUnique_TheSameWayEveryTime()
        {
            var img = NewImage("cursor.png");
            img.AddEffect(Obscure(1, 2, 3, 4));
            var json = ToJson(img);
            var list = json["effects"]!.AsArray();
            foreach (var id in new[] { "same", "same", "", "item.0", "cursor" })
            {
                var copy = list[1]!.DeepClone();
                copy["id"] = id;
                list.Add(copy);
            }

            list.Add(list[0]!.DeepClone()); // a second cursor

            var loaded = FromJson(json);
            Assert.Equal(7, loaded.Effects.Count);
            Assert.Equal(7, Ids(loaded).Distinct().Count());
            Assert.Single(loaded.Effects.OfType<CursorEffect>());
            Assert.DoesNotContain(Ids(loaded), i => i.StartsWith("item."));
            Assert.Equal(Ids(loaded), Ids(FromJson(json)));
        }

        // ---- undo ----------------------------------------------------------------------------

        private static (DrawingCanvas Canvas, GraphicImage Image) OnCanvas(string cursor = null)
        {
            var canvas = new DrawingCanvas { Tool = ToolType.None };
            var img = NewImage(cursor);
            canvas.GraphicsList.Add(img);
            canvas.AddCommandToHistory(false);
            return (canvas, img);
        }

        [AvaloniaFact]
        public void UndoRedo_CoversEveryKindOfEdit()
        {
            // every commit here is also checked against the JSON diff oracle (DEBUG parity assert)
            var (canvas, img) = OnCanvas("cursor.png");
            var states = new List<string> { ToJson(img).ToJsonString() };

            var a = Obscure(0, 0, 10, 10);
            var fill = new FillEffect { Color = Colors.Red, MaskFile = "fill.png", Region = new PixelRect(0, 0, 5, 5) };
            var edits = new Action[]
            {
                () => img.AddEffect(a),
                () => img.AddEffect(fill),
                () => img.ReplaceEffect(fill with { Color = Colors.Blue }),
                () => img.ReplaceEffect(((IQuadEffect)a).WithQuad(((IQuadEffect)a).Quad.Offset(3, 4))),
                () => img.MoveEffect("cursor", 2),
                () => img.Effects.Single(e => e.Id == a.Id).SetVisible(img, false),
                () => img.CursorVisible = false,
                () => img.RemoveEffect(fill.Id),
            };
            foreach (var edit in edits)
            {
                edit();
                canvas.AddCommandToHistory(false);
                states.Add(ToJson(img).ToJsonString());
            }

            for (int i = states.Count - 2; i >= 0; i--)
            {
                canvas.Undo();
                Assert.Equal(states[i], ToJson(img).ToJsonString());
            }

            for (int i = 1; i < states.Count; i++)
            {
                canvas.Redo();
                Assert.Equal(states[i], ToJson(img).ToJsonString());
            }
        }

        [AvaloniaFact]
        public void Undo_ClearsTheEffectSelection()
        {
            var (canvas, img) = OnCanvas();
            var a = Obscure(0, 0, 10, 10);
            img.AddEffect(a);
            canvas.AddCommandToHistory(false);
            img.ReplaceEffect(a with { BlurRadius = 3 });
            canvas.AddCommandToHistory(false);
            img.IsSelected = true;
            img.SelectedEffectId = a.Id;

            canvas.Undo();
            Assert.Equal(8, Assert.IsType<ObscureEffect>(img.Effects[0]).BlurRadius);
            Assert.Null(img.SelectedEffect);
        }

        [AvaloniaFact]
        public void ScrubbingASetting_IsOneUndoStep()
        {
            var (canvas, img) = OnCanvas();
            var a = Obscure(0, 0, 10, 10, ObscureMode.Blur);
            img.AddEffect(a);
            canvas.AddCommandToHistory(false);

            for (int i = 0; i < 10; i++)
            {
                img.ReplaceEffect((ObscureEffect)img.Effects[0] with { BlurRadius = 10 + i });
                canvas.AddCommandToHistory(true);
            }

            canvas.Undo();
            Assert.Equal(a, img.Effects[0]);
        }

        [AvaloniaFact]
        public void OldHistoryFile_StillLoads_AndUndoesToTheOldShapes()
        {
            var (canvas, img) = OnCanvas("cursor.png");
            img.AddEffect(Obscure(0, 0, 10, 10));
            canvas.AddCommandToHistory(false);
            img.AddEffect(Obscure(20, 20, 10, 10, ObscureMode.Blur));
            canvas.AddCommandToHistory(false);

            // the files as a version without effects would have written them
            static JsonObject Strip(JsonObject json)
            {
                json = (JsonObject)json.DeepClone();
                Remove(json);
                return json;

                static void Remove(JsonNode node)
                {
                    if (node is JsonObject obj)
                    {
                        obj.Remove("effects");
                        foreach (var (_, child) in obj)
                            Remove(child);
                    }
                    else if (node is JsonArray array)
                    {
                        foreach (var child in array)
                            Remove(child);
                    }
                }
            }

            var document = Strip(UndoManager.SerializeDocument(canvas));
            var history = Strip((JsonObject)JsonNode.Parse(canvas.SerializeHistory().ToJsonString()));
            Assert.DoesNotContain("\"effects\":", document.ToJsonString() + history["baseline"]!.ToJsonString());

            var reopened = new DrawingCanvas { Tool = ToolType.None };
            reopened.RestoreState(document);
            Assert.True(reopened.TryRestoreHistory(history, document));
            reopened.Undo();
            var restored = Assert.IsType<GraphicImage>(reopened.GraphicsList[0]);
            Assert.Equal(new[] { "cursor", "legacy-1" }, Ids(restored));
            reopened.Undo();
            Assert.Empty(restored.ObscuredShapes);
        }
    }
}
